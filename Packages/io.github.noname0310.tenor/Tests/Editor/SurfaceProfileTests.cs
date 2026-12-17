using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        [TestCase(.09f, .08f, true)]
        [TestCase(.16f, .09f, false)]
        [TestCase(.06f, .06f, false)]
        public void NormalDetailSurvivingTwoOctavesIsSignificant(float initial, float remaining, bool reject)
        {
            var normal = new SurfaceProfile(SurfaceRole.Normal,false);
            SurfaceProfile.OmittedLevels levels = default;
            bool Reject(int mip, float rms) => levels.Reject(normal,TextureQuality.Balanced,mip,.11f,rms,0);
            Assert.That(Reject(0,initial), Is.False);
            Assert.That(Reject(1,initial), Is.False);
            Assert.That(Reject(2,remaining), Is.EqualTo(reject));
        }

        [TestCase(TextureQuality.High,true)]
        [TestCase(TextureQuality.Balanced,false)]
        public void FineSurfaceBudgetSeparatesMainColorAndMaskEdges(TextureQuality quality, bool detailed)
        {
            var main = new SurfaceProfile(SurfaceRole.Color,true);
            var mask = new SurfaceProfile(SurfaceRole.Mask,false);
            SurfaceProfile.OmittedLevels colors = default, masks = default;
            Assert.That(colors.Reject(main,quality,0,.09f,.04f,0), Is.EqualTo(detailed));
            Assert.That(masks.Reject(mask,quality,0,.09f,.04f,.08f), Is.False);
            Assert.That(masks.Reject(mask,quality,1,.01f,.02f,.01f), Is.EqualTo(detailed));
        }

        [TestCase(TextureQuality.High, .10f, .06f, 1f, true)]
        [TestCase(TextureQuality.High, .04f, .06f, 1f, false)]
        [TestCase(TextureQuality.High, .10f, .03f, 1f, false)]
        [TestCase(TextureQuality.High, .10f, .06f, .5f, false)]
        [TestCase(TextureQuality.Balanced, .10f, .06f, 1f, false)]
        [TestCase(TextureQuality.Compact, .10f, .06f, 1f, false)]
        public void HighPreservesProjectedNormalDetailEvenAtOneOctave(
            TextureQuality quality, float fraction, float rms, float footprint, bool reject)
        {
            var normal = new SurfaceProfile(SurfaceRole.Normal, false).WithDensity(footprint / 1600);
            SurfaceProfile.OmittedLevels levels = default;
            Assert.That(levels.Reject(normal, quality, 0, fraction, rms, 0), Is.EqualTo(reject));
        }

        [Test]
        public void InferredDensityOnlyAffectsTheProjectedDetailGuard()
        {
            var profile = new SurfaceProfile(SurfaceRole.Normal, false).WithDensity(.0001f, detailOnly: true);
            var reference = new SurfaceProfile(SurfaceRole.Normal, false);
            SurfaceProfile.OmittedLevels detail = default, baseline = default;
            for (int mip = 0; mip < 2; mip++)
            {
                Assert.That(profile.Projection(TextureQuality.Balanced, mip), Is.EqualTo(1));
                Assert.That(profile.Projection(TextureQuality.High, mip), Is.EqualTo(1));
                Assert.That(detail.Reject(profile,TextureQuality.Balanced,mip,.6f,.11f,0), Is.False);
                Assert.That(baseline.Reject(reference,TextureQuality.Balanced,mip,.6f,.11f,0), Is.EqualTo(mip == 1));
            }
            // A later discarded level can still lose detail at projected size.
            Assert.That(detail.Reject(profile,TextureQuality.Balanced,5,.6f,.11f,0), Is.True);
        }

        [Test]
        public void NormalOutliersMustPersistAcrossAdjacentDroppedMips()
        {
            var normal = new SurfaceProfile(SurfaceRole.Normal, false);
            SurfaceProfile.OmittedLevels omitted = default;
            bool Reject(int mip, float fraction) =>
                omitted.Reject(normal, TextureQuality.Balanced, mip, fraction, 0, 0);
            Assert.That(Reject(0, .31f), Is.False);
            Assert.That(Reject(1, .25f), Is.False);
            Assert.That(Reject(2, .31f), Is.False);
            Assert.That(Reject(3, .32f), Is.True);
            omitted = default;
            Assert.That(Reject(0, .32f), Is.False, "Each candidate gets its own window.");
        }

        [Test]
        public void AngularErrorWindowFollowsFootprintAndQuality()
        {
            var normal = new SurfaceProfile(SurfaceRole.Normal, false);
            var dense = normal.WithDensity(.25f / 640);
            SurfaceProfile.OmittedLevels omitted = default;
            for (int mip = 0; mip <= 3; mip++)
                Assert.That(omitted.Reject(dense, TextureQuality.Balanced, mip, .32f, 0, 0), Is.EqualTo(mip == 3));
            bool RejectPair(SurfaceRole role, TextureQuality quality)
            {
                var profile = new SurfaceProfile(role, false);
                SurfaceProfile.OmittedLevels pair = default;
                return pair.Reject(profile, quality, 0, .32f, 0, 0) || pair.Reject(profile, quality, 1, .32f, 0, 0);
            }
            Assert.That(RejectPair(SurfaceRole.Normal, TextureQuality.Compact), Is.False);
            Assert.That(RejectPair(SurfaceRole.Normal, TextureQuality.High), Is.True);
            Assert.That(RejectPair(SurfaceRole.Mask, TextureQuality.High), Is.False);
            Assert.That(RejectPair(SurfaceRole.Color, TextureQuality.High), Is.False);
        }

        [Test]
        public void NormalStrengthPrecedesReconstructionAndIsLocalToOneComparison()
        {
            var a = Make(32,32,(_,__) => new Color(1,.5f,0,1));
            var b = Make(32,32,(_,__) => new Color(1,.5f,0,.5f));
            float Error(float scale) => metrics.Error(a,b,TextureMeaning.Normal,0,0,.5f,normalScale: scale).Rms;
            // Unit XY decodes to 90 degrees. At half strength the same
            // encoded XY decodes to 30 degrees, with a half-chord error.
            Assert.That(Error(1f),Is.EqualTo(Mathf.Sin(Mathf.PI/4)).Within(.01f));
            Assert.That(Error(.5f),Is.EqualTo(Mathf.Sin(Mathf.PI/12)).Within(.01f));
            Assert.That(Error(0f),Is.EqualTo(0f));
            Assert.That(metrics.Error(a,b,TextureMeaning.Normal,0,0,.5f).Rms,
                Is.EqualTo(Mathf.Sin(Mathf.PI/4)).Within(.01f));
        }

        [Test]
        public void SurfaceInputsUseOnlySamplingEvidenceAndDecodedValues()
        {
            var state = new SurfaceConsumers();
            var image = Make(512,512,(x,y) => x<100 ? Color.white : Color.black,false);
            state.Add(false,false,TextureChannels.All);
            var f = metrics.Features(image,TextureMeaning.Color);
            Assert.That(state.Profile(image).Classify(f).Role, Is.EqualTo(SurfaceRole.Mask));
            state.Add(false,true,TextureChannels.All);
            var main = state.Profile(image).Classify(f);
            Assert.That(main.Role,Is.EqualTo(SurfaceRole.Color));
            Assert.That(main.Main, Is.True);
            state.Add(true,false,TextureChannels.All);
            Assert.That(state.MixedNormals,Is.True);
            Assert.That(state.Profile(image).Role,Is.EqualTo(SurfaceRole.Unknown));
            var linear = Make(128,128,(x,y) => new Color(x/128f,y/128f,.5f,1));
            state = default;
            state.Add(false,false,TextureChannels.All);
            Assert.That(state.Profile(linear).Role,Is.EqualTo(SurfaceRole.Unknown));
            var candidate = new SurfaceProfile(SurfaceRole.Unknown, false, inspectLinear: true);
            Assert.That(candidate.Classify(f).Role, Is.EqualTo(SurfaceRole.Mask));
            Assert.That(candidate.Classify(metrics.Features(linear,TextureMeaning.Data)).Role, Is.EqualTo(SurfaceRole.Unknown));
            Assert.That(state.Profile(linear).Classify(f).Role, Is.EqualTo(SurfaceRole.Unknown));
            state.Add(false,false,TextureChannels.Red);
            Assert.That(state.Profile(linear).Role,Is.EqualTo(SurfaceRole.Mask));
        }

        [Test]
        public void OnlyUnanimousContinuousWeightsCanRelaxTheMidpointCheck()
        {
            var original = Make(128,128,(_,__) => new Color(.47f,.47f,.47f,1));
            var mixed = Make(128,128,(_,__) => new Color(.53f,.53f,.53f,1));
            var features = metrics.Features(original, TextureMeaning.Data, TextureChannels.Red);
            var delta = metrics.Error(original, mixed, TextureMeaning.Data, 0, 0, .5f, TextureChannels.Red);
            Assert.That(delta.Boundaries, Is.EqualTo(1));
            Assert.That(delta.PeakWeight, Is.EqualTo(.06f).Within(.005f));
            var all = new SurfaceConsumers();
            all.Add(false,false,TextureChannels.Red,SurfaceHint.BlendWeight);
            all.Add(false,false,TextureChannels.Red,SurfaceHint.BlendWeight);
            var weights = all.Profile(original).Classify(features);
            Assert.That(weights.BlendWeight, Is.True);
            Assert.That(weights.Risk(TextureQuality.Balanced,TextureMeaning.Data,delta,.5f), Is.LessThan(1));
            foreach (var other in new[] { SurfaceHint.None, SurfaceHint.Mask, SurfaceHint.Color, SurfaceHint.Mask | SurfaceHint.BlendWeight })
            {
                var consumers = all;
                consumers.Add(false,false,TextureChannels.Red,other);
                var profile = consumers.Profile(original).Classify(features);
                Assert.That(profile.BlendWeight,Is.False);
                Assert.That(profile.Risk(TextureQuality.Balanced,TextureMeaning.Data,delta,.5f),Is.GreaterThan(1));
            }

            var binary = Make(128,128,(x,y) => x < 24 ? Color.white : Color.black);
            Assert.That(all.Profile(binary).Classify(metrics.Features(binary, TextureMeaning.Data, TextureChannels.Red))
                .BlendWeight,Is.False);
            var punch = Make(128,128,(_,__) => new Color(.53f,.53f,.53f,.48f));
            var cut = metrics.Error(original, punch, TextureMeaning.Data, 0, 0, .5f);
            Assert.That(weights.Risk(TextureQuality.Balanced,TextureMeaning.Data,cut,.5f),Is.GreaterThan(1));
        }

        [Test]
        public void UnresolvedBlendWeightsRequireMaskEvidenceAndMeasureDecodedCoefficients()
        {
            var a = Make(64,64,(_,__) => new Color(.70f,.70f,.70f,1),false);
            var b = Make(64,64,(_,__) => new Color(.78f,.78f,.78f,1),false);
            var colorful = Make(64,64,(_,__) => new Color(.78f,.23f,.31f,1),false);
            var consumers = new SurfaceConsumers();
            consumers.Add(false,false,TextureChannels.All,SurfaceHint.BlendWeight);
            var needs = new SurfaceRequirements();
            needs.Add(SurfaceHint.BlendWeight,false,false);
            var expected = consumers.Profile(a);
            Assert.That(needs.Confirm(ref expected,true), Is.True);
            Assert.That(expected.Role, Is.EqualTo(SurfaceRole.Unknown));
            Assert.That(expected.Classify(metrics.Features(colorful,TextureMeaning.Color)).Role, Is.EqualTo(SurfaceRole.Unknown));
            var profile = expected.Classify(metrics.Features(a,TextureMeaning.Color));
            Assert.That(profile.Role, Is.EqualTo(SurfaceRole.Mask));
            Assert.That(profile.BlendWeight, Is.True);
            var delta = metrics.Error(a,b,TextureMeaning.Color,0,0,.5f);
            float Sample(float c) => QualitySettings.activeColorSpace == ColorSpace.Linear ? Mathf.GammaToLinearSpace(c) : c;
            Assert.That(delta.PeakWeight,Is.EqualTo(Sample(.78f) - Sample(.70f)).Within(.012f));
        }

        [Test]
        public void OnlyUnanimousColorEvidenceCanDisambiguateGrayscale()
        {
            var surface = Make(128,128,(x,y) => Color.Lerp(Color.gray, Color.white, x/128f),false);
            var tonal = metrics.Features(surface, TextureMeaning.Color);
            Assert.That(tonal.MaskLike, Is.True);
            Assert.That(tonal.BinaryLike, Is.False);
            var state = new SurfaceConsumers();
            state.Add(false,false,TextureChannels.Rgb,SurfaceHint.Color);
            var agreed = state.Profile(surface);
            Assert.That(agreed.Classify(tonal).Role, Is.EqualTo(SurfaceRole.Color));
            var binary = Make(128,128,(x,y) => x < 24 ? Color.white : Color.black,false);
            Assert.That(agreed.Classify(metrics.Features(binary,TextureMeaning.Color)).Role, Is.EqualTo(SurfaceRole.Mask));
            foreach (var hint in new[] { SurfaceHint.Mask, SurfaceHint.None, SurfaceHint.Color | SurfaceHint.Mask })
            {
                var mixed = state;
                mixed.Add(false,false,TextureChannels.All,hint);
                Assert.That(mixed.Profile(surface).Classify(tonal).Role, Is.EqualTo(SurfaceRole.Mask));
            }
            state.Add(false,false,TextureChannels.Red,SurfaceHint.Color);
            Assert.That(state.Profile(surface).Role, Is.EqualTo(SurfaceRole.Mask));
        }

        [Test]
        public void TextureCutoutErrorsAreChargedToTheCorrespondingThresholdAndLane()
        {
            Color Value(float r,float g,float a) => new Color(r,g,.0f,a);
            var a = Make(128,128,(x,y) => Value(x<64 ? 1:0, x==1&&y==1 ? 1:0, x==1&&y==1 ?.8f:x<64 ?.6f:.4f));
            var b = Make(128,128,(x,y) => Value(x<65 ? 1:0, x==1&&y==1 ? 1:0, x==1&&y==1 ?.8f:x<65 ?.6f:.4f));
            var c = Make(128,128,(x,y) => Value(x<65 ? 1:0, 0, x<65 ?.6f:.4f));
            AlphaThresholds threshold = .5f;
            threshold = threshold.With(.7f);
            var shift = metrics.Error(a,b,TextureMeaning.Data,0,0,threshold);
            var missing = metrics.Error(a,c,TextureMeaning.Data,0,0,threshold);
            Assert.That(shift.LostCoverage,Is.EqualTo(1f/64).Within(.0001f));
            Assert.That(shift.LostBoundary,Is.EqualTo(1f/64).Within(.0001f));
            Assert.That(missing.LostCoverage,Is.GreaterThan(.99f));
            Assert.That(missing.LostBoundary,Is.GreaterThan(.99f));
            var mask = new SurfaceProfile(SurfaceRole.Mask,false);
            Assert.That(mask.Risk(TextureQuality.Compact,TextureMeaning.Data,missing,threshold),Is.GreaterThan(1));
        }

        [Test]
        public void ColorCodedMaskUsesShaderVisibleThresholdsForAllFourLanes()
        {
            // The color metric applies a square root. Testing 0.5 in this
            // space would misclassify the 0.25 to 0.5 range of a linear mask.
            var a = Make(128,128,(x,y) => new Color(x == 17 ? .9f : .1f,.2f,0,.5f));
            var b = Make(128,128,(x,y) => new Color(x == 17 ? .28f : .1f,.2f,0,.5f));
            var c = Make(128,128,(x,y) => new Color(x == 17 ? .49f : .1f,.2f,0,.5f));
            var changed = metrics.Error(a,b,TextureMeaning.Color,0,0,.5f);
            var below = metrics.Error(b,c,TextureMeaning.Color,0,0,.5f);
            Assert.That(changed.LostBoundary, Is.GreaterThan(.99f));
            Assert.That(changed.Boundaries, Is.EqualTo(1f/128).Within(.00001f));
            Assert.That(below.Boundaries, Is.Zero);
        }

        [TestCase(SurfaceRole.Color)]
        [TestCase(SurfaceRole.Mask)]
        public void HighFrequencySurfacesNeedAnEntireSpareMip(SurfaceRole role)
        {
            var image = Own(new Texture2D(1024, 1024, TextureFormat.RGBA32, true));
            var detail = new TextureFeatures(new Vector4(.09f, .06f, 0, 1),
                new Vector4(.04f, .01f, .5f, .09f), default, default, 1);
            Assert.That(detail.Complexity, Is.InRange(.86f, .95f));
            var surface = new SurfaceProfile(role, true);
            int Limit(float metersPerTexel) =>
                surface.WithDensity(metersPerTexel).Limit(image, TextureQuality.Balanced, detail);
            Assert.That(Limit(0), Is.Zero);
            Assert.That(Limit(.51f / 640f), Is.Zero, "Half size would undersample the reference view");
            Assert.That(Limit(.49f / 640f), Is.GreaterThan(0));
        }

        [TestCase(0f)]
        [TestCase(.00005f)]
        public void SparseMarkCannotBeLostThroughTheNativeMipBudget(float meters)
        {
            var image = Make(512,512,(x,y) => x==451 && y==333 ? Color.white : Color.black,false);
            var mask = new SurfaceProfile(SurfaceRole.Mask,false).WithDensity(meters);
            var result = Own(TextureSelection.Select(metrics,image,TextureQuality.Compact,
                TextureMeaning.Color,true,.5f,BuildTarget.StandaloneWindows64,out _,
                TextureChannels.All,mask,nativeOnly:true));
            Assert.That(result,Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemovingTheOnlyVisibleCutoutPixelIsNeverAValidEncoding(bool animated)
        {
            const byte low = 127;
            var mark = (byte)(animated ? 126 : 128);
            var source = Make(256,256,(x,y) => new Color32(25,25,25,x == 77 && y == 56 ? mark : low));
            var candidate = Make(256,256,(x,y) => new Color32(25,25,25,low));
            AlphaThresholds thresholds = animated ? AlphaThresholds.All : .5f;
            var error = metrics.Error(source,candidate,TextureMeaning.Color,0,0,thresholds);
            Assert.That(error.Coverage, Is.GreaterThan(0));
            Assert.That(error.Coverage, Is.LessThan(.0001f));
            if (!animated) Assert.That(error.LostCoverage, Is.EqualTo(1));
            var role = new SurfaceProfile(SurfaceRole.Color,true).WithDensity(.00005f);
            foreach (var quality in new[] { TextureQuality.High, TextureQuality.Balanced, TextureQuality.Compact })
            {
                Assert.That(role.Risk(quality,TextureMeaning.Color,error,thresholds), Is.GreaterThan(1));
                Assert.That(error.Risk(quality,TextureMeaning.Color), Is.GreaterThan(1),
                    "Retained block encodings must also pass the minority check");
            }
            var result = Own(TextureSelection.Select(metrics,source,TextureQuality.Balanced,
                TextureMeaning.Color,true,thresholds,BuildTarget.StandaloneWindows64,out _,
                TextureChannels.All,role,nativeOnly:true));
            Assert.That(result,Is.Null);
        }

        [Test]
        public void SingleImageScoresRespectTheMeasuredCeilingAndFavorSavingsAtLaterMips()
        {
            const long original = 4096;
            double Score(long bytes, float risk) =>
                new EncodingCost(bytes, risk, 1).ImageScore(original, TextureQuality.Balanced);
            Assert.That(Score(64, .48f), Is.LessThan(Score(256,.36f)));
            Assert.That(Score(64, .98f), Is.GreaterThan(Score(256,.05f)));
            Assert.That(Score(64, 1.01f), Is.EqualTo(double.PositiveInfinity));
            Assert.That(Score(64, float.NaN), Is.EqualTo(double.PositiveInfinity));
            Assert.That(Score(4096, 0), Is.EqualTo(double.PositiveInfinity));
        }

        [TestCase(TextureChannels.Red, false, TextureFormat.DXT1)]
        [TestCase(TextureChannels.Red, true, TextureFormat.DXT5)]
        [TestCase(TextureChannels.All, false, TextureFormat.DXT5)]
        public void NativeMipSelectionCanAlsoDropUnreadAlpha(
            TextureChannels lanes, bool inferred, TextureFormat expected)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT5) ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1)) Assert.Ignore("Requires BC1 and BC3.");
            var map = Own(new Texture2D(512, 512, TextureFormat.DXT5, true, true));
            var data = map.GetRawTextureData<byte>();
            for (int i = 0; i < data.Length; i++) data[i] = 0;
            for (int i = 0; i < data.Length; i += 16)
            {
                data[i] = 96;
                data[i+9] = 248;
            }
            map.Apply(false, false);
            var result = Own(TextureSelection.Select(metrics, map, TextureQuality.Balanced, TextureMeaning.Data,
                true, default, BuildTarget.StandaloneWindows64, out var cost, lanes,
                new SurfaceProfile(SurfaceRole.Mask, false), nativeOnly: inferred));
            Assert.That(result, Is.Not.Null);
            Assert.That(result.width, Is.LessThan(map.width));
            Assert.That(result.format, Is.EqualTo(expected));
            Assert.That(cost.Bytes, Is.EqualTo(TextureSelection.Size(result)));
            Assert.That(cost.Risk, Is.Zero.Within(.0001f));
        }

        [Test]
        public void SingleLevelScalarMapsKeepTheOriginalStreamingFlag()
        {
            var map = Own(new Texture2D(128,128,TextureFormat.RGBA32,false,true));
            if (!ScalarBlocks.Supports(map,TextureChannels.Red,TextureMeaning.Data,BuildTarget.StandaloneWindows64))
                Assert.Ignore("Native scalar encoder unavailable.");
            map.Apply(false,false);
            Assert.That(TextureMipChain.EnableStreaming(map,3,true), Is.True);
            var result = Own(ScalarBlocks.Encode(map,TextureChannels.Red,TextureMeaning.Data));
            Assert.That(result,Is.Not.Null);
            Assert.That(result.mipmapCount,Is.EqualTo(1));
            Assert.That(result.streamingMipmaps,Is.True);
            Assert.That(result.streamingMipmapsPriority,Is.EqualTo(3));
        }

        [Test]
        public void RedMaskEncoderHandlesBothPalettesAndCrossWordIndices()
        {
            var map = Make(128,64,(x,y) => Color.black);
            if (!ScalarBlocks.Supports(map, TextureChannels.Red, TextureMeaning.Data, BuildTarget.StandaloneWindows64) ||
                !ScalarBlocks.SupportsRed(map, TextureChannels.Red, TextureMeaning.Data))
                Assert.Ignore("Native BC4 encoder unavailable.");
            for (int mip = 0; mip < map.mipmapCount; mip++)
            {
                int w = Mathf.Max(1,map.width >> mip);
                int h = Mathf.Max(1,map.height >> mip);
                var bytes = new Color32[w*h];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int index = ((x&3) + 4*(y&3) + mip) & 7;
                    int value = (x & 4) == 0 ? 3 + 35*index :
                        index == 0 ? 0 : index == 7 ? 255 : 100 + (index-1) * 8;
                    bytes[y*w+x] = new Color32((byte)value,(byte)x,(byte)y,(byte)(x+y));
                }
                map.SetPixels32(bytes,mip);
            }
            map.Apply(false,false);
            var result = Own(ScalarBlocks.Encode(map,TextureChannels.Red,TextureMeaning.Data,redBlock:true));
            Assert.That(result, Is.Not.Null);
            Assert.That(result.format, Is.EqualTo(TextureFormat.BC4));
            Assert.That(result.streamingMipmaps, Is.True);
            // Check the bit layout exactly before allowing the device's
            // interpolation precision. Direct3D 11.3 sections 19.5.2, 19.5.9.
            // https://microsoft.github.io/DirectX-Specs/d3d/archive/D3D11_3_FunctionalSpec.htm
            for (int i = 0; i < map.mipmapCount; i++)
            {
                var raw = result.GetPixelData<byte>(i);
                var pixels = map.GetPixels32(i);
                int width = Mathf.Max(1,map.width >> i), maxSpan = 0;
                for (int k = 0; k < pixels.Length; k++)
                {
                    int x = k % width, y = k / width;
                    int start = 8*((x >> 2) + (y >> 2)*((width + 3) >> 2));
                    int a = raw[start], b = raw[start+1];
                    maxSpan = Mathf.Max(maxSpan, Mathf.Abs(a-b));
                    ulong bits = 0;
                    for (int j = 7; j >= 2; j--) bits = bits << 8 | raw[start+j];
                    int id = (int)(bits >> (3*((x&3)+4*(y&3))) & 7UL);
                    float decoded = id == 0 ? a : id == 1 ? b :
                        a > b ? ((8-id)*a + (id-1)*b)/7f :
                        id < 6 ? ((6-id)*a + (id-1)*b)/5f : id == 6 ? 0 : 255;
                    if (decoded != pixels[k].r)
                        Assert.Fail($"BC4 mip {i}, ({x},{y}) decoded {decoded}, expected {pixels[k].r}.");
                }
                float threshold = 1f/65535f + .03f*maxSpan/255f;
                Assert.That(metrics.Error(map,result,TextureMeaning.Data,i,i,.5f,TextureChannels.Red).Peak,
                    Is.LessThan(threshold), "hardware mip " + i);
            }
            Assert.That(ScalarBlocks.SupportsRed(map, TextureChannels.Rgb, TextureMeaning.Data), Is.False);
            Assert.That(ScalarBlocks.SupportsRed(map, TextureChannels.Green, TextureMeaning.Data), Is.False);
            Assert.That(ScalarBlocks.SupportsRed(map, TextureChannels.Red, TextureMeaning.Color), Is.False);
        }

        [Test]
        public void MipCopyUsesRawNormalChannelsAtEveryLevel()
        {
            var normal = Make(128,128,(x,y) => new Color(1,(x+.5f)/128,1,(y+.5f)/128));
            var destination = Own(new Texture2D(32,32,TextureFormat.RGBA32,true,true));
            metrics.CollectMasks(new[] { normal,normal,normal,normal },new[] { 0,1,2,3 },destination,2);
            for (int i = 0; i < destination.mipmapCount; i++)
                CollectionAssert.AreEqual(normal.GetPixels32(i+2),destination.GetPixels32(i));
        }
    }
}
