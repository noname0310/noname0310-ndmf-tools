using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        private readonly List<Object> owned = new();
        private TextureMetrics metrics;

        [SetUp]
        public void SetUp()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Requires a compute-capable editor.");
            metrics = TextureMetrics.Create();
            Assert.That(metrics, Is.Not.Null);
        }

        [TearDown]
        public void TearDown()
        {
            metrics?.Dispose();
            for (int i = owned.Count - 1; i >= 0; i--)
                if (owned[i] != null) Object.DestroyImmediate(owned[i]);
            owned.Clear();
        }

        private T Own<T>(T item) where T : Object { owned.Add(item); return item; }

        private Texture2D Make(int width, int height, Func<int,int,Color> pixel, bool linear = true)
        {
            var result = Own(new Texture2D(width, height, TextureFormat.RGBA32, true, linear));
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) pixels[y * width + x] = pixel(x,y);
            result.SetPixels32(pixels);
            result.filterMode = FilterMode.Bilinear;
            result.Apply();
            return result;
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void TinyDetailsCannotBorrowTheBackgroundErrorBudget(bool opacity, bool wrap)
        {
            var background = opacity ? Color.clear : Color.white;
            var mark = opacity ? new Color(0,0,0,1) : new Color(.12f,.12f,.12f,1);
            var image = Make(512,256,(x,y) =>
            {
                int dx = wrap ? Math.Min(x,512-x) : x-133;
                int dy = y-107;
                return dx*dx+dy*dy <= 5 ? mark : background;
            }, false);
            image.wrapMode = TextureWrapMode.Repeat;
            var error = metrics.Error(image,image,TextureMeaning.Color,0,1,default);
            var profile = new SurfaceProfile(SurfaceRole.Color, false).WithDensity(.00001f);
            Assert.That(error.Rms, Is.LessThan(.01f));
            Assert.That(error.SmallDetailLoss, Is.GreaterThan(.16f));
            Assert.That(profile.Risk(TextureQuality.Balanced, TextureMeaning.Color, error, default), Is.GreaterThan(1));
            Assert.That(metrics.Error(image,image,TextureMeaning.Color,0,0,default).SmallDetailLoss, Is.Zero);
            if (opacity)
                Assert.That(metrics.Error(image,image,TextureMeaning.Color,0,1,default,TextureChannels.Rgb).SmallDetailLoss, Is.Zero);
        }

        [Test]
        public void DenseDotsUseTheSurfaceErrorBudget()
        {
            var image = Make(256,256,(x,y) =>
            {
                int dx = x % 16 - 8, dy = y % 16 - 8;
                return dx*dx+dy*dy <= 5 ? Color.black : Color.white;
            });
            image.wrapMode = TextureWrapMode.Repeat;
            var e = metrics.Error(image, image, TextureMeaning.Color, 0, 1, default);
            Assert.That(e.Peak, Is.GreaterThan(.16f));
            Assert.That(e.SmallDetailLoss, Is.Zero);
        }

        [Test]
        public void BusyRegionsElsewhereDoNotDiluteAnIsolatedSpot()
        {
            var image = Make(256,256,(x,y) =>
            {
                if (x < 128) return (x+y)%2 == 0 ? Color.white : Color.black;
                int dx = x-190, dy = y-105;
                return dx*dx+dy*dy <= 5 ? Color.black : Color.white;
            });
            var e = metrics.Error(image,image,TextureMeaning.Color,0,1,default);
            Assert.That(e.SmallDetailLoss, Is.GreaterThan(.16f));
            var options = TextureQualitySettings.Preset(TextureQuality.Balanced);
            Assert.That(float.IsInfinity(e.Risk(options,TextureMeaning.Color)), Is.True);
            options.SmallDetailLoss = 1;
            Assert.That(float.IsInfinity(e.Risk(options,TextureMeaning.Color)), Is.False);
        }

        [Test]
        public void StraightEdgesAndFlatAreasDoNotTriggerIsolatedDetailProtection()
        {
            var image = Make(128,128,(x,y) => x < 71 ? Color.white : Color.black);
            var error = metrics.Error(image,image,TextureMeaning.Color,0,1,default);
            Assert.That(error.Peak, Is.GreaterThan(.1f));
            Assert.That(error.SmallDetailLoss, Is.Zero);
        }

        [TestCase(0.125f, FilterMode.Bilinear)]
        [TestCase(1f, FilterMode.Trilinear)]
        [TestCase(-0.5f, FilterMode.Trilinear)]
        public void NativeTexelComparisonIgnoresSamplerBiasOnAlignedGrids(float bias, FilterMode filter)
        {
            var source = Make(80, 208, (_,__) => Color.black);
            var target = Make(40, 104, (_,__) => Color.black);
            source.mipMapBias = target.mipMapBias = bias;
            source.filterMode = target.filterMode = filter;
            var texels = Enumerable.Repeat((Color32)Color.white,40*104).ToArray();
            source.SetPixels32(texels,1);
            target.SetPixels32(texels,0);
            source.Apply(false,false);
            target.Apply(false,false);
            Assert.That(metrics.Error(source,source,TextureMeaning.Data,1,1,.5f).Peak,Is.Zero);
            Assert.That(metrics.Error(source,target,TextureMeaning.Data,1,0,.5f).Peak,Is.Zero);
            Assert.That(metrics.Error(source,target,TextureMeaning.Data,1,1,.5f).Peak,Is.GreaterThan(.9f));
        }

        [TestCase(TextureWrapMode.Repeat, TextureWrapMode.Clamp, FilterMode.Bilinear)]
        [TestCase(TextureWrapMode.Clamp, TextureWrapMode.Repeat, FilterMode.Trilinear)]
        [TestCase(TextureWrapMode.Mirror, TextureWrapMode.MirrorOnce, FilterMode.Trilinear)]
        [TestCase(TextureWrapMode.MirrorOnce, TextureWrapMode.Repeat, FilterMode.Point)]
        public void NativeReductionUsesUnbiasedSamplesAcrossWrapSeams(
            TextureWrapMode u, TextureWrapMode v, FilterMode filter)
        {
            var source = Make(128,64,(_,__) => Color.black);
            var target = Make(64,32,(x,y) =>
                new Color32((byte)(x*4), (byte)(y*8), (byte)((x^y)*4),255));
            target.filterMode = filter;
            target.wrapModeU = u;
            target.wrapModeV = v;
            // Make accidental reads from the next mip easy to identify.
            target.SetPixels32(Enumerable.Repeat((Color32)Color.white,32*16).ToArray(),1);
            target.Apply(false,false);
            var baseline = metrics.Error(source,target,TextureMeaning.Data,0,0,.5f);
            target.mipMapBias = 1f;
            var result = metrics.Error(source,target,TextureMeaning.Data,0,0,.5f);
            Assert.That(result.Peak, Is.EqualTo(baseline.Peak).Within(.001f));
            Assert.That(result.Rms, Is.EqualTo(baseline.Rms).Within(.001f));
            Assert.That(result.Boundaries, Is.EqualTo(baseline.Boundaries).Within(.001f));
            Assert.That(target.mipMapBias, Is.EqualTo(1f));
            Assert.That(target.wrapModeU, Is.EqualTo(u));
            Assert.That(target.wrapModeV, Is.EqualTo(v));
        }

        [Test]
        public void SharedAlphaThresholdsAccountForAllConsumers()
        {
            var a = Make(32,32,(_,__) => new Color(.5f,.5f,.5f,68f / 255));
            var b = Make(32,32,(_,__) => new Color(.5f,.5f,.5f,70f / 255));
            AlphaThresholds initial = .5f;
            float Coverage(AlphaThresholds c) => metrics.Error(a,b,TextureMeaning.Color,0,0,c).Coverage;
            Assert.That(Coverage(initial), Is.Zero);
            Assert.That(Coverage(initial.With(.27f).With(.1f).With(.1f)), Is.EqualTo(1));
            Assert.That(Coverage(initial.With(.8f).With(.9f).With(.27f)), Is.EqualTo(1));
            Assert.That(Coverage(initial.With(.7f).With(.8f).With(.9f)), Is.Zero);
            Assert.That(Coverage(initial.With(.7f).With(.8f).With(.9f).With(.2f)), Is.EqualTo(1));
            Assert.That(Coverage(AlphaThresholds.All), Is.EqualTo(1));
            Assert.That(Coverage(initial.With(-.001f).With(1.1f).With(0).With(.2f).With(.8f).With(1f)), Is.Zero);
            Assert.That(Coverage(initial.With(-.1f).With(.27f)), Is.EqualTo(1));
            Assert.That(Coverage(AlphaThresholds.All.With(-.1f)), Is.EqualTo(1));
            Assert.That(Coverage(initial.With(float.NaN)), Is.EqualTo(1));
            Assert.That(Coverage(initial.With(float.NegativeInfinity)), Is.EqualTo(1));
        }

        [Test]
        public void AlphaCoverageUsesOnlyTheThresholdsOfActualConsumers()
        {
            var a = Make(32,32,(x,y) => new Color(1,1,1,x == y ? 127f / 255 : 1));
            var b = Make(32,32,(x,y) => new Color(1,1,1,x == y ? 134f / 255 : 1));
            AlphaThresholds cuts = default;
            cuts = cuts.With(.001f);
            var original = metrics.Error(a,b,TextureMeaning.Color,0,0,cuts);
            Assert.That(original.LostCoverage, Is.Zero);
            Assert.That(original.PeakAlpha, Is.GreaterThan(0));
            var shared = metrics.Error(a,b,TextureMeaning.Color,0,0,cuts.With(.5f));
            Assert.That(shared.LostCoverage, Is.EqualTo(1));
            Assert.That(metrics.Error(a,b,TextureMeaning.Color,0,0,AlphaThresholds.All).Coverage, Is.GreaterThan(0));
        }

        [Test]
        public void TrainedResidualFitsAContinuousNonlinearColorCurve()
        {
            var first = new Vector4[1024];
            var second = new Vector4[1024];
            for (int i = 0; i < first.Length; i++)
            {
                float x = i / 1023f;
                first[i] = new Vector4(x, .75f, .25f, 1);
                second[i] = new Vector4(x * x, .25f, Mathf.Max(0, x - .6f), 1);
            }
            var linear = ColorModel.Fit(first, second, false);
            var neural = ColorModel.Fit(first, second, true);
            Assert.That(neural.TrainingError, Is.LessThan(linear.TrainingError * .15));
            Assert.That(neural.Expression(), Does.Contain("max(0.0,dot"));
            Assert.That(neural.Decode(new Vector4(.53f,.75f,.25f,1)).x, Is.EqualTo(.53f * .53f).Within(.015));
            second[123].w = 0;
            Assert.That(ColorModel.Fit(first, second, true), Is.Null);
        }

        [Test]
        public void SingleSampleReconstructionIsOptInAndVerifiesTheGpuSignal()
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear) Assert.Ignore("Only linear output uses fitted colors.");
            var x = Make(128,128,(i,j) => new Color(.2f + .006f*i,.3f + .005f*j,.4f,1), false);
            var y = Make(128,128,(i,j) => new Color(.7f * (.2f+.006f*i),.8f*(.3f+.005f*j),.5f,1), false);
            var images = new[] {x,y};
            long size = 2 * TextureSelection.Size(x);
            Assert.That(SamplingPlanner.Choose(images,size,TextureQuality.Balanced,false), Is.Null);
            var p = SamplingPlanner.Choose(images,size,TextureQuality.Balanced,true);
            Assert.That(p, Is.TypeOf<LearnedLayout>());
            Assert.That(p.Label, Is.EqualTo("Affine"));
            var encoded = Own(p.CreateImage());
            Assert.That(encoded.streamingMipmaps, Is.True);
            Assert.That(p.Cost.Bytes, Is.EqualTo(TextureSelection.Size(encoded)).And.EqualTo(size/2));
            var model = ColorModel.Fit(metrics.Samples(x), metrics.Samples(y), true);
            Assert.That(metrics.Reconstructed(y,x,model,0,new Vector4(.5f,.5f,.5f,1)).Peak, Is.LessThan(.025f));
            Assert.That(metrics.Error(x,x,TextureMeaning.Color,0,0,.5f).Peak, Is.LessThan(.0001f));
        }

        [Test]
        public void RejectRareFeaturesAndChangesInAuthoredMips()
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear) Assert.Ignore("Only linear output uses fitted colors.");
            var a = Make(128,128,(i,j) => new Color(.2f+.006f*i,.3f+.005f*j,.4f,1), false);
            var b = Make(128,128,(i,j) => new Color(.75f*(.2f+.006f*i),.85f*(.3f+.005f*j),.5f,1), false);
            var images = new[] {a,b};
            long budget = TextureSelection.Size(a) * 2;
            Assert.That(LearnedLayout.Plan(images,budget,1,TextureQuality.Compact,true),Is.Not.Null);
            b.SetPixel(2,3,new Color(.3f,.1f,.5f,.25f),2);
            b.Apply(false);
            Assert.That(LearnedLayout.Plan(images,budget,1,TextureQuality.Compact,true),Is.Null);
            b.Apply(true);
            b.SetPixel(73,89, Color.white);
            b.Apply(false);
            Assert.That(LearnedLayout.Plan(images,budget,1,TextureQuality.Compact,true),Is.Null);
        }

        [TestCase(32,32)]
        [TestCase(133,233)]
        [TestCase(1024,512)]
        [TestCase(5,3)]
        public void DetectsBothHighFrequenciesAndIsolatedPixels(int w, int h)
        {
            var flat = Make(w,h,(x,y)=>Color.white);
            var checker = Make(w,h,(x,y)=>(x+y)%2==0?Color.white:Color.black);
            var dot = Make(w,h,(x,y)=>x==2&&y==1?Color.black:Color.white);
            var a = metrics.Features(flat, TextureMeaning.Color);
            var b = metrics.Features(checker, TextureMeaning.Color);
            Assert.That(a.Opaque, Is.True);
            Assert.That(a.Complexity, Is.LessThan(.02f));
            Assert.That(b.Complexity, Is.GreaterThan(a.Complexity + .3f));
            Assert.That(b.Spectrum, Is.GreaterThan(.1f));
            var e = metrics.Error(dot,flat,TextureMeaning.Color,0,0,.5f);
            Assert.That(e.Peak, Is.EqualTo(1f).Within(.001f));
            Assert.That(e.Risk(TextureQuality.Compact, TextureMeaning.Color), Is.GreaterThan(1));
            var perfect = metrics.Error(checker, checker, TextureMeaning.Color,0,0,.5f);
            Assert.That(perfect.Rms, Is.LessThan(.004f));
        }

        [TestCase(TextureMeaning.Normal)]
        [TestCase(TextureMeaning.Data)]
        [TestCase(TextureMeaning.Color)]
        public void PreservesSmallCutoutsOrChangesOfNormal(TextureMeaning type)
        {
            var a = Make(512,512,(x,y)=>Color.white);
            var b = Make(512,512,(x,y)=>x==3&&y==9?Color.clear:Color.white);
            var e = metrics.Error(a,b,type,0,0,.5f);
            Assert.That(e.Risk(TextureQuality.Balanced,type), Is.GreaterThan(1));
            if (type != TextureMeaning.Normal) Assert.That(e.Coverage, Is.EqualTo(1f / (512 * 512)).Within(1e-9f));
        }

        [TestCase(true, 1024, 256, 512)]
        [TestCase(true, 128, 512, 512)]
        [TestCase(true, 128, 128, 128)]
        [TestCase(false, 128, 512, 64)]
        [TestCase(false, 512, 32, 256)]
        public void GenericImageErrorCannotBypassTheSizeFloor(bool main, int width, int height, int expected)
        {
            var quality = TextureQualitySettings.Preset(TextureQuality.Balanced);
            quality.MainMinimum = TextureExtent.Size512;
            quality.OtherMinimum = TextureExtent.Size64;
            var source = Make(width, height, (x, y) => Color.white, false);
            var profile = new SurfaceProfile(SurfaceRole.Color, main);
            var result = Own(TextureSelection.Select(metrics, source, quality, TextureMeaning.Color,
                true, .5f, BuildTarget.StandaloneWindows64, out _, profile: profile));
            var image = result != null ? result : source;
            Assert.That(Mathf.Max(image.width, image.height), Is.EqualTo(expected));
            Assert.That(Mathf.Min(image.width, image.height), Is.GreaterThanOrEqualTo(16));
        }

        [Test]
        public void PrimaryReaderKeepsItsSizeBudgetEvenIfColorClassificationIsUnknown()
        {
            var readers = new SurfaceConsumers();
            readers.Add(false, false, TextureChannels.All);
            readers.Add(false, true, TextureChannels.All);
            var texture = Own(new Texture2D(512, 256, TextureFormat.RGBA32, true, true));
            var profile = readers.Profile(texture);
            Assert.That(profile.Main, Is.True);
            Assert.That(profile.SizeLimit(texture, TextureQuality.High), Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CompressionSearchRejectsAResizedCheckerAndRetainsAllMips(bool linear)
        {
            // Start one octave above the preset's 128-pixel minimum.
            var flat = Make(256,256,(x,y)=>new Color(.25f,.5f,.75f,1),linear);
            var smaller = Own(TextureSelection.Select(metrics,flat,TextureQuality.Balanced, TextureMeaning.Color,
                true,.5f,BuildTarget.StandaloneWindows64,out var cost));
            Assert.That(smaller,Is.Not.Null);
            Assert.That(smaller.width, Is.EqualTo(128));
            Assert.That(cost.Bytes,Is.LessThan(TextureSelection.Size(flat)));
            Assert.That(smaller.isDataSRGB, Is.EqualTo(flat.isDataSRGB));
            var sharp = Make(128,128,(x,y)=>(x+y)%2==0?Color.white:Color.black,linear);
            var kept = Own(TextureSelection.Select(metrics,sharp,TextureQuality.Compact,TextureMeaning.Color,
                true,.5f,BuildTarget.StandaloneWindows64,out _));
            Assert.That(kept == null || kept.width == sharp.width, Is.True);
            Assert.That(sharp.width, Is.EqualTo(128));
        }

        [TestCase(TextureChannels.Red, true)]
        [TestCase(TextureChannels.Green, false)]
        [TestCase(TextureChannels.Blue, true)]
        public void NativeScalarBlocksPreserveOneChannelAndEveryAuthoredMip(TextureChannels lane, bool linear)
        {
            var map = Make(40, 1040, (x,y) => Color.white, linear);
            var meaning = linear ? TextureMeaning.Data : TextureMeaning.Color;
            if (!ScalarBlocks.Supports(map, lane, meaning, BuildTarget.StandaloneWindows64))
                Assert.Ignore("Requires a desktop D3D11 device.");
            map.wrapModeU = TextureWrapMode.Repeat;
            map.wrapModeV = TextureWrapMode.Clamp;
            map.mipMapBias = .125f;
            for (int i = 0; i < map.mipmapCount; i++)
            {
                int w = Math.Max(1, map.width >> i), h = Math.Max(1, map.height >> i);
                var pixels = new Color32[w*h];
                for (int p = 0; p < pixels.Length; p++)
                {
                    Color c = new Color((p % 3) * .4f, (p % 13) * .075f, .375f, (p & 1));
                    c[MaskLayout.Lane(lane)] = ((p % w + p / w + i) & 1) == 1 ? 1f : 0f;
                    pixels[p] = c;
                }
                map.SetPixels32(pixels, i);
            }
            map.Apply(false, false);
            var result = Own(ScalarBlocks.Encode(map, lane, meaning));
            Assert.That(result, Is.Not.Null);
            Assert.That(result.format, Is.EqualTo(TextureFormat.DXT1));
            Assert.That(result.isDataSRGB, Is.EqualTo(map.isDataSRGB));
            Assert.That(result.mipmapCount, Is.EqualTo(map.mipmapCount));
            Assert.That(result.streamingMipmaps, Is.True);
            Assert.That(result.wrapModeU, Is.EqualTo(map.wrapModeU));
            Assert.That(result.wrapModeV, Is.EqualTo(map.wrapModeV));
            Assert.That(result.mipMapBias, Is.EqualTo(map.mipMapBias));
            for (int l = 0; l < map.mipmapCount; l++)
                Assert.That(metrics.Error(map, result, meaning, l, l, .5f, lane).Peak, Is.LessThan(.002f), "mip " + l);
            Assert.That(ScalarBlocks.Supports(map, lane, meaning, BuildTarget.Android), Is.False);
            Assert.That(ScalarBlocks.Supports(map, lane, TextureMeaning.Normal, BuildTarget.StandaloneWindows64), Is.False);
            Assert.That(ScalarBlocks.Supports(map, TextureChannels.Alpha, meaning, BuildTarget.StandaloneWindows64), Is.False);
            Assert.That(ScalarBlocks.Supports(map, TextureChannels.All, meaning, BuildTarget.StandaloneWindows64), Is.False);
        }

        [TestCase(TextureChannels.Red, true)]
        [TestCase(TextureChannels.Blue, false)]
        public void ScalarMipViewsReadTheOriginalLevels(TextureChannels channel, bool red)
        {
            var source = Make(128,64,(x,y) => Color.white, red);
            var meaning = red ? TextureMeaning.Data : TextureMeaning.Color;
            if (!ScalarBlocks.Supports(source, channel, meaning, BuildTarget.StandaloneWindows64) ||
                red && !ScalarBlocks.SupportsRed(source,channel,meaning)) Assert.Ignore("Requires native block support.");
            for (int i = 0; i < source.mipmapCount; i++)
            {
                int width = Math.Max(1,source.width >> i);
                int height = Math.Max(1,source.height >> i);
                var pixels = new Color32[width * height];
                for (int p = 0; p < pixels.Length; p++) pixels[p] = ((p + i) & 1) == 0 ? Color.white : Color.black;
                source.SetPixels32(pixels,i);
            }
            source.Apply(false,false);
            var result = Own(ScalarBlocks.Encode(source,channel,meaning,red,firstLevel:2));
            Assert.That(result.width, Is.EqualTo(32));
            Assert.That(result.height, Is.EqualTo(16));
            Assert.That(result.mipmapCount, Is.EqualTo(source.mipmapCount - 2));
            for (int j = 0; j < result.mipmapCount; j++)
                Assert.That(metrics.Error(source,result,meaning,j+2,j,.5f,channel).Peak,Is.LessThan(.002f));
            Assert.That(ScalarBlocks.Encode(source,channel,meaning,red,firstLevel:-1), Is.Null);
            Assert.That(ScalarBlocks.Encode(source,channel,meaning,red,firstLevel:source.mipmapCount), Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ProvenMaskCanReduceAndReencodeInOneDecision(bool surfaceBudget)
        {
            var source = Make(256,256,(x,y) => new Color(1,(x%13)/13f,(y%11)/11f,1),false);
            const TextureChannels channel = TextureChannels.Red;
            const TextureMeaning meaning = TextureMeaning.Color;
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!ScalarBlocks.Supports(source,channel,meaning,target) || !SystemInfo.SupportsTextureFormat(TextureFormat.BC7))
                Assert.Ignore("Requires a desktop D3D11 device supporting BC7.");
            EditorUtility.CompressTexture(source,TextureFormat.BC7,TextureCompressionQuality.Best);
            source.Apply(false,false);
            var mask = new SurfaceProfile(SurfaceRole.Mask,false);
            var quality = TextureQualitySettings.Preset(TextureQuality.Balanced);
            if (!surfaceBudget) quality.SmoothMipReduction = 0;
            Assert.That(mask.Limit(source, quality, metrics.Features(source, meaning, channel)),
                Is.EqualTo(surfaceBudget ? 1 : 0));
            var result = Own(TextureSelection.Select(metrics,source,quality,meaning,true,.5f,
                target,out var cost,channel,mask));
            Assert.That(result, Is.Not.Null);
            Assert.That(result.width, Is.EqualTo(128));
            Assert.That(result.format, Is.EqualTo(TextureFormat.DXT1));
            Assert.That(cost.Risk, Is.LessThanOrEqualTo(1));
            int offset = source.mipmapCount - result.mipmapCount;
            float measuredRisk = 0;
            for (int i = 0; i < source.mipmapCount; i++)
            {
                // The input was BC7 encoded. Variation in unrelated lanes
                // can shift its red endpoint, even for an all-white source.
                var error = metrics.Error(source,result,meaning,i,Math.Max(0,i-offset),.5f,channel);
                // Only the omitted level may use a surface error bound.
                // Every BC1 block retained in the result uses the image bound.
                float risk = error.Risk(quality, meaning);
                if (surfaceBudget && i == 0) risk = Mathf.Min(risk, mask.Risk(quality,meaning,error,.5f));
                measuredRisk = Mathf.Max(measuredRisk, risk);
                Assert.That(error.LostBoundary, Is.Zero);
            }
            Assert.That(measuredRisk, Is.LessThanOrEqualTo(1));
            Assert.That(cost.Risk, Is.EqualTo(measuredRisk).Within(.0001f));
            var uncertain = Own(TextureSelection.Select(metrics,source,quality,meaning,true,.5f,
                target,out _,channel,mask,nativeOnly:true));
            Assert.That(uncertain == null || uncertain.graphicsFormat == source.graphicsFormat, Is.True);
        }

        [Test]
        public void ScalarStorageRequiresAProofCoveringAllReaders()
        {
            // Use two endpoint colors per BC7 block. Extra source
            // quantization would otherwise also test the error threshold.
            var source = Make(128, 64, (x,y) =>
                new Color(x & 1, (y >> 2) & 1, 1 - (x & 1), (y >> 3) & 1), false);
            const TextureMeaning meaning = TextureMeaning.Color;
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!ScalarBlocks.Supports(source, TextureChannels.Red, meaning, target) ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.BC7)) Assert.Ignore("Requires BC7 and desktop D3D11.");
            EditorUtility.CompressTexture(source, TextureFormat.BC7, TextureCompressionQuality.Best);
            source.Apply(false, false);
            Assert.That(source.format, Is.EqualTo(TextureFormat.BC7));
            var candidate = Own(TextureSelection.Select(metrics, source, TextureQuality.Balanced, meaning,
                false, .5f, target, out var cost, TextureChannels.Red));
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate.format, Is.EqualTo(TextureFormat.DXT1));
            Assert.That(candidate.width, Is.EqualTo(source.width));
            Assert.That(cost.Bytes * 2, Is.EqualTo(TextureSelection.Size(source)));
            Assert.That(cost.Risk, Is.LessThanOrEqualTo(1));
            foreach (var other in new[] { TextureChannels.Green, TextureChannels.Alpha, TextureChannels.All })
                Assert.That(Own(TextureSelection.Select(metrics, source, TextureQuality.Compact, meaning,
                    false, .5f, target, out _, TextureChannels.Red | other)), Is.Null);
        }

        [Test]
        public void ExplicitMipRejectsChangesOfSizeAndComparesTheWholeChain()
        {
            var source = Make(128,128,(x,y)=>Color.black);
            source.SetPixels(Enumerable.Repeat(Color.red,64*64).ToArray(),1);
            source.Apply(false,false);
            var result = Own(TextureSelection.Select(metrics,source,TextureQuality.Balanced,TextureMeaning.Data,
                false,.5f,BuildTarget.StandaloneWindows64,out _));
            if (result == null) return;
            Assert.That(result.width, Is.EqualTo(128));
            Assert.That(result.mipmapCount,Is.EqualTo(source.mipmapCount));
            Assert.That(metrics.Error(source,result,TextureMeaning.Data,1,1,.5f).Peak,Is.LessThan(.02));
        }

        [Test]
        public void MipCopyIsBitwiseAndPreservesIndependentSamplerAxes()
        {
            var source = Make(127,66,(x,y)=>new Color(x/127f,y/66f,.5f,1));
            source.wrapModeU = TextureWrapMode.Repeat;
            source.wrapModeV = TextureWrapMode.Mirror;
            var image = TextureMipChain.Read(source);
            var result = Own(image.CopyFrom(1));
            Assert.That(result.wrapModeV,Is.EqualTo(source.wrapModeV));
            Assert.That(result.wrapModeU,Is.EqualTo(source.wrapModeU));
            Assert.That(result.width, Is.EqualTo(63));
            CollectionAssert.AreEqual(source.GetRawTextureData().Skip(127*66*4).ToArray(),result.GetRawTextureData());
        }

        [TestCase(0)]
        [TestCase(3)]
        [TestCase(-2)]
        public void GeneratedMipAssetsRetainStreamingAfterSerialization(int priority)
        {
            var source = Make(128,64,(x,y)=>new Color(x/128f,y/64f,.2f,1));
            Assert.That(TextureMipChain.EnableStreaming(source,priority), Is.True);
            Assert.That(source.streamingMipmaps,Is.True);
            var original = source.GetRawTextureData();
            var result = Own(TextureMipChain.Read(source).CopyFrom(1));
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/TENORStreamingTest.asset");
            try
            {
                AssetDatabase.CreateAsset(result,path);
                AssetDatabase.SaveAssetIfDirty(result);
                AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var image = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                Assert.That(image.streamingMipmaps, Is.True);
                Assert.That(image.streamingMipmapsPriority, Is.EqualTo(priority));
                Assert.That(image.width, Is.EqualTo(64));
                CollectionAssert.AreEqual(original.Skip(128*64*4).ToArray(),image.GetRawTextureData());
                Assert.That(TextureMipChain.EnableStreaming(image,5), Is.False);
                Assert.That(image.streamingMipmapsPriority, Is.EqualTo(priority));
            }
            finally { AssetDatabase.DeleteAsset(path); }
            Assert.That(source.streamingMipmapsPriority, Is.EqualTo(priority));
            CollectionAssert.AreEqual(original, source.GetRawTextureData());
        }

        [Test]
        public void DecodingCanOutweighStorageSavings()
        {
            long baseline = 512 * 512;
            Assert.That(new EncodingCost(90000,0,1.4f).Score(baseline,TextureQuality.Balanced),Is.LessThan(1d));
            Assert.That(new EncodingCost(30000,0,6f).Score(baseline,TextureQuality.Balanced),Is.GreaterThan(1d));
            Assert.That(new EncodingCost(1,1.01f,1).Score(baseline,TextureQuality.Compact),Is.EqualTo(double.PositiveInfinity));
        }
        [TestCase(2, TextureFormat.RG16)]
        [TestCase(3, TextureFormat.RGBA32)]
        [TestCase(4, TextureFormat.RGBA32)]
        public void PacksIndependentMasksAcrossEveryMip(int count, TextureFormat format)
        {
            var images = new List<Texture2D>();
            for (int slot = 0; slot < count; slot++)
            {
                var t = Make(128, 64, (x,y) =>
                {
                    float c = ((x * (slot + 1) + y * 3) % 97) / 96f;
                    return new Color(c,c,c,1);
                });
                t.wrapModeU = TextureWrapMode.Repeat;
                t.wrapModeV = TextureWrapMode.Mirror;
                Assert.That(TextureMipChain.EnableStreaming(t, -2), Is.True);
                images.Add(t);
            }
            long before = images.Sum(TextureSelection.Size);
            var layout = SamplingPlanner.Choose(images, before, TextureQuality.Balanced, false);
            Assert.That(layout, Is.TypeOf<ChannelLayout>());
            var output = Own(layout.CreateImage());
            Assert.That(output.format, Is.EqualTo(format));
            Assert.That(output.mipmapCount, Is.EqualTo(images[0].mipmapCount));
            Assert.That(output.wrapModeV, Is.EqualTo(TextureWrapMode.Mirror));
            Assert.That(output.streamingMipmaps, Is.True);
            Assert.That(output.streamingMipmapsPriority, Is.EqualTo(-2));
            Assert.That(TextureSelection.Size(output), Is.EqualTo(layout.Cost.Bytes).And.LessThan(before));
            var raw = output.GetRawTextureData();
            int width = count == 2 ? 2 : 4;
            for (int row = 0; row < count; row++)
            {
                var expected = images[row].GetRawTextureData();
                for (int i = 0; i < raw.Length / width; i++)
                    if (raw[width*i + row] != expected[i*4]) Assert.Fail($"Row {row}, texel {i}");
            }
        }

        [Test]
        public void RejectsMixedSamplersAndInsufficientSavings()
        {
            var a = Make(64,64,(x,y) => Color.red * (x/63f));
            var b = Make(64,64,(x,y) => Color.cyan * (y/63f));
            var images = new[]{a,b};
            long size = images.Sum(TextureSelection.Size);
            Assert.That(SamplingPlanner.Choose(images, 1, TextureQuality.Compact, false), Is.Null);
            b.filterMode = FilterMode.Point;
            Assert.That(SamplingPlanner.Choose(images, size, TextureQuality.Compact, false), Is.Null);
            b.filterMode = a.filterMode;
            b.mipMapBias = .5f;
            Assert.That(SamplingPlanner.Choose(images, size, TextureQuality.Compact, false), Is.Null);
            b.mipMapBias = 0;
            Assert.That(TextureMipChain.EnableStreaming(b,1), Is.True);
            Assert.That(SamplingPlanner.Choose(images, size, TextureQuality.Compact, false), Is.Null);
        }

        [Test]
        public void ConstantChannelsKeepHardwareSrgbAndAlpha()
        {
            var a = Make(32,32,(x,y)=>new Color32(0,0,0,213),false);
            var b = Make(32,32,(x,y)=>new Color32(200,200,200,213),false);
            var images = new[]{a,b};
            var plan = SamplingPlanner.Choose(images, images.Sum(TextureSelection.Size), TextureQuality.High, false);
            Assert.That(plan, Is.TypeOf<ChannelLayout>());
            var t = Own(plan.CreateImage());
            Assert.That(t.isDataSRGB,Is.True);
            Assert.That(t.width,Is.EqualTo(2));
            Assert.That(t.streamingMipmaps,Is.True);
            var pixels = t.GetRawTextureData();
            for(int i = 0; i < pixels.Length; i += 4)
            {
                Assert.That(pixels[i], Is.EqualTo(200));
                Assert.That(pixels[i+3], Is.EqualTo(213));
            }
        }

        [Test]
        public void DivergentLastMipCannotUseConstantRepresentation()
        {
            var a = Make(64,64,(x,y)=>Color.black);
            var b = Make(64,64,(x,y)=>Color.white);
            b.SetPixel(0,0,Color.red,b.mipmapCount-1);
            b.Apply(false,false);
            var images = new[]{a,b};
            var t = Own(SamplingPlanner.Choose(images,images.Sum(TextureSelection.Size),TextureQuality.High,false).CreateImage());
            Assert.That(t.width,Is.EqualTo(64));
            Assert.That(t.GetRawTextureData().Last(),Is.EqualTo(0));
        }
    }
}
