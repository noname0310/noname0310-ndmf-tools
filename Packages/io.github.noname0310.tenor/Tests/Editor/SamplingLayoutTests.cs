using System;
using System.Linq;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        private Texture2D Sparse(bool compressed, int center, int last, TextureWrapMode wrap, byte background = 0)
        {
            var image = Own(new Texture2D(512, 512, TextureFormat.RGBA32, true, true));
            image.filterMode = FilterMode.Bilinear;
            image.anisoLevel = 1;
            image.wrapMode = wrap;
            for (int m = 0; m < image.mipmapCount; m++)
            {
                int width = Math.Max(1,512>>m);
                var pixels = Enumerable.Repeat(new Color32(0,0,background,255),width*width).ToArray();
                if (m <= last)
                {
                    int r = Math.Max(1,14 >> m);
                    for (int x = (center>>m)-r; x < (center>>m)+r; x++)
                    for (int y = (264>>m)-r; y < (264>>m)+r; y++)
                        pixels[y*width+x] = new Color32(255,(byte)(16*m),64,255);
                }
                image.SetPixels32(pixels,m);
            }
            image.Apply(false);
            if (compressed)
            {
                EditorUtility.CompressTexture(image,TextureFormat.DXT1,TextureCompressionQuality.Normal);
                image.Apply(false);
            }
            return image;
        }

        private static void RequireD3D()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Windows shader output.");
        }

        private Material TestDecoder(SamplingPlan plan, Texture2D data)
        {
            var symbols = new MaterialSampleSymbols("Read_", "_Data", "_Row");
            var text = @"Shader ""Hidden/TENOR/Sampling" + Guid.NewGuid().ToString("N") + @""" {
Properties { _Data (""Data"",2D)=""black"" {} _Signal (""Source"",2D)=""black"" {} }
SubShader { Pass {
 Cull Off ZWrite Off ZTest Always
 HLSLPROGRAM
 #pragma vertex vert_img
 #pragma fragment frag
 #pragma target 5.0
 #include ""UnityCG.cginc""
 Texture2D<float4> _Signal, _Data;
 SamplerState sampler_Signal, sampler_Data;
 uint _Row;
 float _Level;
 struct Payload {
 uint reserved;
 " + plan.EmitMethods(symbols) + @"
 };
 float4 frag(v2f_img i):SV_Target
 {
   Payload reader = (Payload)0;
   float2 uv = i.uv*1.5-.25;
   float4 a = _Signal.SampleLevel(sampler_Signal,uv,_Level);
   float4 b = reader.SampleLevel(sampler_Data,uv,_Level);
   float d = max(max(abs(a.r-b.r),abs(a.g-b.g)),max(abs(a.b-b.b),abs(a.a-b.a)));
   float4 gradA = _Signal.SampleGrad(sampler_Signal,uv,ddx(uv),ddy(uv));
   float4 gradB = reader.SampleGrad(sampler_Data,uv,ddx(uv),ddy(uv));
   float4 native = _Signal.Sample(sampler_Signal,uv);
   float4 mapped = reader.Sample(sampler_Data,uv);
   return float4(d,length(gradA-gradB),length(native-mapped),a.x);
 }
 ENDHLSL
} }
}";
            var shader = Own(ShaderUtil.CreateShaderAsset(text,true));
            Assert.That(ShaderUtil.ShaderHasError(shader),Is.False,string.Join("\n",
                ShaderUtil.GetShaderMessages(shader).Select(m=>m.message)));
            var material = Own(new Material(shader));
            material.SetTexture("_Data", data);
            return material;
        }

        private void CompareOnGpu(Material decoder, Texture2D source, int row, float limit)
        {
            var old = RenderTexture.active;
            var buffer = RenderTexture.GetTemporary(256,256,0,RenderTextureFormat.ARGBFloat,RenderTextureReadWrite.Linear);
            var back = Own(new Texture2D(256,256,TextureFormat.RGBAFloat,false,true));
            try
            {
                decoder.SetTexture("_Signal",source);
                decoder.SetInteger("_Row",row);
                bool visible = false;
                for (int level = 0; level < source.mipmapCount; level++)
                {
                    decoder.SetFloat("_Level",level);
                    Graphics.Blit(null,buffer,decoder);
                    RenderTexture.active = buffer;
                    back.ReadPixels(new Rect(0,0,256,256),0,0);
                    var read = back.GetRawTextureData<Color>();
                    float peak = 0;
                    for (int p = 0; p < read.Length; p++)
                    {
                        var c = read[p];
                        peak = Mathf.Max(peak,Mathf.Max(c.r,Mathf.Max(c.g,c.b)));
                        if (level == 0 && c.a > .1f) visible = true;
                    }
                    Assert.That(peak,Is.LessThan(limit),$"Row {row}, mip {level}");
                }
                Assert.That(visible,Is.True);
                Assert.That(ShaderUtil.ShaderHasError(decoder.shader),Is.False);
            }
            finally { RenderTexture.active = old; RenderTexture.ReleaseTemporary(buffer); }
        }

        [TestCase(false,TextureWrapMode.Repeat)]
        [TestCase(true,TextureWrapMode.Repeat)]
        [TestCase(false,TextureWrapMode.Clamp)]
        public void SparseAtlasKeepsCompressedBlocksAndMips(bool compressed, TextureWrapMode wrap)
        {
            RequireD3D();
            var a = Sparse(compressed,216,3,wrap);
            var b = Sparse(compressed,352,0,wrap);
            var pair = new[]{a,b};
            long size = TextureSelection.Size(a)+TextureSelection.Size(b);
            var winner = SamplingPlanner.Choose(pair,size,TextureQuality.Balanced,true);
            Assert.That(winner,Is.TypeOf<SparseLayout>());
            var atlas = Own(winner.CreateImage());
            Assert.That(atlas.streamingMipmaps,Is.True);
            Assert.That(atlas.format,Is.EqualTo(a.format));
            Assert.That(TextureSelection.Size(atlas),Is.EqualTo(winner.Cost.Bytes).And.LessThan(size/3));
            var decoder = TestDecoder(winner,atlas);
            CompareOnGpu(decoder,a,0,.005f);
            CompareOnGpu(decoder,b,1,.005f);
        }

        [Test]
        public void SparseAtlasCanFollowAResizeWithoutSpendingAnotherImageBudget()
        {
            RequireD3D();
            var a = Sparse(true,216,3,TextureWrapMode.Repeat);
            var b = Sparse(true,352,0,TextureWrapMode.Repeat);
            var pair = new[] { a,b };
            long size = pair.Sum(TextureSelection.Size);
            var plan = SamplingPlanner.Choose(pair,size,TextureQuality.High,false,allowSparse:true);
            Assert.That(plan, Is.TypeOf<SparseLayout>());
            var decoder = TestDecoder(plan,Own(plan.CreateImage()));
            CompareOnGpu(decoder,a,0,.005f);
            CompareOnGpu(decoder,b,1,.005f);
            var inputs = pair.Select(t => new IndependentPacking.Input
            {
                Texture = t, Bytes = TextureSelection.Size(t), Channels = TextureChannels.All,
                AllowLoss = false, AllowNativeAtlas = true
            }).ToList();
            var selected = IndependentPacking.Select(inputs,TextureQuality.High).Single();
            Assert.That(selected.Plan,Is.TypeOf<SparseLayout>());
            inputs[0].ExplicitMip = true;
            Assert.That(IndependentPacking.Select(inputs,TextureQuality.High),Is.Empty);
            Assert.That(SamplingPlanner.Choose(pair,size,TextureQuality.High,false,allowSparse:false),Is.Null);
        }

        [Test]
        public void GlobalSparseSearchSkipsIncompatibleBackgroundsAndEdgeContact()
        {
            RequireD3D();
            var a = Sparse(true,216,3,TextureWrapMode.Repeat);
            var b = Sparse(true,352,0,TextureWrapMode.Repeat);
            var images = new[]{ a, Sparse(true,14,0,TextureWrapMode.Repeat),
                Sparse(true,216,2,TextureWrapMode.Repeat,255), Sparse(true,352,1,TextureWrapMode.Repeat,128),
                Sparse(true,144,2,TextureWrapMode.Repeat,192), b };
            var inputs = images.Select(t => new IndependentPacking.Input
            {
                Texture = t, AllowLoss = true, Channels = TextureChannels.All, Bytes = TextureSelection.Size(t)
            }).ToList();
            var pack = IndependentPacking.Select(inputs,TextureQuality.High).Single(o => o.Plan is SparseLayout);
            CollectionAssert.AreEquivalent(new[]{a,b}, pack.Images);
            var atlas = Own(pack.Plan.CreateImage());
            var decoder = TestDecoder(pack.Plan, atlas);
            CompareOnGpu(decoder, a, Array.IndexOf(pack.Images, a), .005f);
            CompareOnGpu(decoder, b, Array.IndexOf(pack.Images, b), .005f);
            inputs[0].ExplicitMip = true;
            Assert.That(IndependentPacking.Select(inputs,TextureQuality.High).Any(o=>o.Plan is SparseLayout), Is.False);
        }

        [Test]
        public void DifferentConstantExteriorsNeverShareOneSparseAtlas()
        {
            var a = Sparse(false,160,2,TextureWrapMode.Clamp,126);
            var b = Sparse(false,224,1,TextureWrapMode.Clamp,127);
            var c = Sparse(false,344,1,TextureWrapMode.Clamp,126);
            using var metrics = TextureMetrics.Create();
            var survey = new SparseLayout.Survey(metrics);
            Assert.That(survey.Match(a,b), Is.False);
            Assert.That(survey.Match(a,c), Is.True);
            Assert.That(survey.Inspect(a), Is.SameAs(survey.Inspect(a)));
            long budget = TextureSelection.Size(a) * 2;
            Assert.That(SparseLayout.Plan(new[]{a,b}, budget, 1, TextureQuality.High, survey:survey), Is.Null);
            Assert.That(SparseLayout.Plan(new[]{a,c}, budget, 1, TextureQuality.High, survey:survey), Is.Not.Null);
        }

        [TestCase(false,TextureWrapMode.Repeat,false)]
        [TestCase(true,TextureWrapMode.Repeat,true)]
        [TestCase(false,TextureWrapMode.Clamp,true)]
        [TestCase(true,TextureWrapMode.Clamp,false)]
        public void CompactSeveralIslandsPerImageWithoutChangingTheSampleDomain(bool compressed, TextureWrapMode wrap, bool two)
        {
            RequireD3D();
            Texture2D Make(int offset)
            {
                var t = Sparse(false, 90 + offset, 2, wrap);
                t.filterMode = FilterMode.Trilinear;
                for (int mip = 0; mip <= 3; mip++)
                {
                    int size = t.width >> mip;
                    var pixels = t.GetPixels32(mip);
                    int px = (418 - offset) >> mip;
                    int py = (72 + offset) >> mip;
                    for (int y = py - 1; y <= py + 2; y++)
                    for (int x = px - 1; x <= px + 2; x++)
                        pixels[y * size + x] = new Color32((byte)(255 - offset),128,232,255);
                    // A mark present only on an authored mip must survive.
                    if (mip == 2) pixels[(412 >> mip) * size + (386 >> mip)] = new Color32(255,255,0,255);
                    t.SetPixels32(pixels, mip);
                }
                t.Apply(false);
                if (compressed)
                {
                    EditorUtility.CompressTexture(t,TextureFormat.DXT1,TextureCompressionQuality.Normal);
                    t.Apply(false);
                }
                return t;
            }
            var images = two ? new[] { Make(0), Make(31) } : new[] { Make(0) };
            var bytes = images.Sum(t => TextureSelection.Size(t));
            var plan = SparseLayout.Plan(images,bytes,1,TextureQuality.High);
            Assert.That(plan, Is.Not.Null);
            var data = Own(plan.CreateImage());
            Assert.That(TextureSelection.Size(data), Is.LessThan(bytes / 3));
            var decoder = TestDecoder(plan,data);
            for (int i = 0; i < images.Length; i++) CompareOnGpu(decoder,images[i],i,.005f);
            if (two) return;
            var candidate = new IndependentPacking.Input { Texture = images[0], Bytes = bytes, AllowLoss = true };
            var offers = new System.Collections.Generic.List<IndependentPacking.Input> { candidate };
            var picked = IndependentPacking.Select(offers,TextureQuality.High,allowSingles:true).Single();
            Assert.That(picked.Plan.Cost.Bytes, Is.EqualTo(plan.Cost.Bytes));
            candidate.ExplicitMip = true;
            Assert.That(IndependentPacking.Select(offers,TextureQuality.High,allowSingles:true), Is.Empty);
        }

        [Test]
        public void RejectUnsafeCrops()
        {
            var a = Sparse(false,256,3,TextureWrapMode.Repeat);
            var b = Sparse(false,256,1,TextureWrapMode.Repeat);
            SparseLayout Plan() => SparseLayout.Plan(new[]{a,b},TextureSelection.Size(a)*2,1,TextureQuality.High);
            Assert.That(Plan(),Is.Not.Null);
            a.filterMode = b.filterMode = FilterMode.Point;
            Assert.That(Plan(),Is.Null);
            a.filterMode = b.filterMode = FilterMode.Bilinear;
            a.anisoLevel = b.anisoLevel = 4;
            Assert.That(Plan(),Is.Null);
            a.anisoLevel = b.anisoLevel = 1;
            b.SetPixel(0,0,Color.red,8);
            b.Apply(false);
            Assert.That(Plan(),Is.Null);
            b.SetPixel(0,0,Color.black,8);
            b.SetPixel(511,17,Color.red,0);
            b.Apply(false);
            Assert.That(Plan(),Is.Null);
        }

        [Test]
        public void ReconstructedColorUsesOneNativeFilteredReadOnGpu()
        {
            RequireD3D();
            if (QualitySettings.activeColorSpace != ColorSpace.Linear) Assert.Ignore("Only linear output uses fitted colors.");
            var x = Make(128,128,(i,j) => new Color(.2f+.006f*i,.3f+.005f*j,.4f,1), false);
            var y = Make(128,128,(i,j) => new Color(.7f*(.2f+.006f*i),.8f*(.3f+.005f*j),.5f,1), false);
            var layout = LearnedLayout.Plan(new[]{x,y},TextureSelection.Size(x)*2,1,TextureQuality.Balanced,true);
            var encoded = Own(layout.CreateImage());
            var decoder = TestDecoder(layout,encoded);
            CompareOnGpu(decoder,x,0,.04f);
            CompareOnGpu(decoder,y,1,.04f);
        }
    }
}
