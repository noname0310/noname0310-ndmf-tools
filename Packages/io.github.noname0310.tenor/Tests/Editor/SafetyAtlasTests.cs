using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        [TestCase(SafetyAppearance.Atlas, true, true, true, 2)]
        [TestCase(SafetyAppearance.PreserveOriginal, true, true, true, 0)]
        [TestCase(SafetyAppearance.ColorOnly, true, true, true, 0)]
        [TestCase(SafetyAppearance.Atlas, false, true, true, 0)]
        [TestCase(SafetyAppearance.Atlas, true, false, true, 0)]
        [TestCase(SafetyAppearance.Atlas, true, true, false, 0)]
        public void IndependentFallbackRequiresExplicitSharingAndImageChanges(
            SafetyAppearance mode, bool resize, bool share, bool decoders, int expected)
        {
            var root = Own(new GameObject("Separate draws"));
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.ShareTextures = share;
            settings.ShareWithShaderDecoders = decoders;
            settings.OptimizeTextures = resize;
            settings.PackMaterialTextures = false;
            settings.SafetyFallback = mode;
            settings.AtlasSize = SafetyAtlasSize.Size256;
            var processor = new TextureProcessor(settings);
            var image = Own(new Texture2D(128, 1024, TextureFormat.RGBA32, true, false));
            Assert.That(processor.IndependentFallbackLevel(null, "_MainTex", image), Is.EqualTo(expected));
            Assert.That(processor.IndependentFallbackLevel(null, "_EmissionMap", image), Is.Zero);
            image.filterMode = FilterMode.Point;
            Assert.That(processor.IndependentFallbackLevel(null, "_MainTex", image), Is.Zero);
        }

        [TestCase(1024, 64, 0, SafetyAtlasSize.Size128, 3)]
        [TestCase(64, 1024, 0, SafetyAtlasSize.Size512, 1)]
        [TestCase(256, 256, 0, SafetyAtlasSize.Size256, 0)]
        [TestCase(128, 64, 0, SafetyAtlasSize.Size256, 0)]
        [TestCase(1000, 499, 0, SafetyAtlasSize.Size256, 2)]
        [TestCase(1024, 128, 1, SafetyAtlasSize.Size256, 0)]
        [TestCase(1024, 64, 2, SafetyAtlasSize.Size256, 0)]
        [TestCase(1024, 64, 0, (SafetyAtlasSize)0, 0)]
        public void IndependentFallbackUsesAnExistingMipWithinTheRequestedLimit(
            int width, int height, int levels, SafetyAtlasSize limit, int expected)
        {
            var root = Own(new GameObject("Native mip chain"));
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.OptimizeTextures = settings.ShareTextures = settings.ShareWithShaderDecoders = true;
            settings.SafetyFallback = SafetyAppearance.Atlas;
            settings.AtlasSize = limit;
            var image = Own(new Texture2D(width, height, TextureFormat.RGBA32,
                levels == 0 ? Texture.GenerateAllMips : levels, false));
            var processor = new TextureProcessor(settings);
            Assert.That(processor.IndependentFallbackLevel(null, "_MainTex", image), Is.EqualTo(expected));
            settings.PreserveTextures = new List<Texture2D> { image };
            Assert.That(new TextureProcessor(settings).IndependentFallbackLevel(null, "_MainTex", image), Is.Zero);
        }

        [Test]
        public void FallbackPolicyDefaultsToPrioritizingThePrimaryAppearance()
        {
            var template = AssetDatabase.LoadAssetAtPath<GameObject>(TENORTextureOptimizer.SettingsTemplatePath);
            var entries = template.GetComponentsInChildren<TENORTextureOptimizer>(true);
            Assert.That(entries, Is.Not.Empty);
            foreach (var entry in entries)
            {
                Assert.That(entry.AllowSecondaryFallbackChanges, Is.True);
                Assert.That(entry.SafetyFallback, Is.EqualTo(SafetyAppearance.Atlas));
            }
            var root = new GameObject("Independent optimizer");
            try { Assert.That(root.AddComponent<TENORTextureOptimizer>().AllowSecondaryFallbackChanges, Is.True); }
            finally { Object.DestroyImmediate(root); }
        }

        [TestCase(SafetyAppearance.PreserveOriginal, true, false)]
        [TestCase(SafetyAppearance.Atlas, true, true)]
        [TestCase(SafetyAppearance.Atlas, false, false)]
        [TestCase(SafetyAppearance.ColorOnly, true, true)]
        [TestCase(SafetyAppearance.ColorOnly, false, false)]
        public void FallbackRelaxationRequiresAnAlternateAppearance(SafetyAppearance mode, bool simplify, bool expected)
        {
            var encoder = new DrawEncoder(null, null, mode, _ => false, new TextureQualitySettings(), false,
                simplifyFallback: simplify);
            Assert.That(encoder.AllowSecondaryFallbackChanges, Is.EqualTo(expected));
        }

        [TestCase(SafetyAppearance.Atlas, false, 2)]
        [TestCase(SafetyAppearance.Atlas, false, 7)]
        [TestCase(SafetyAppearance.Atlas, true, 5)]
        [TestCase(SafetyAppearance.ColorOnly, false, 7)]
        [TestCase(SafetyAppearance.ColorOnly, true, 3)]
        public void SafetyPagesKeepIndependentTilesAtEveryMip(SafetyAppearance mode, bool cutout, int count)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Requires D3D11.");
            var standard = Shader.Find("Standard");
            if (standard == null) Assert.Ignore("Requires the built-in render pipeline.");
            var tiles = new List<SurfaceEncoding.Tile>();
            var colors = new[] { Color.red, Color.green, Color.blue };
            for (int i = 0; i < count; i++)
            {
                var input = Own(new Material(standard));
                Color value = colors[i % colors.Length];
                if (cutout)
                {
                    input.EnableKeyword("_ALPHATEST_ON");
                    input.SetFloat("_Cutoff", .25f);
                    value.a = .25f;
                }
                input.mainTexture = Make(16, 16, (_, __) => value);
                tiles.Add(new SurfaceEncoding.Tile(input, false, cutout) { Min = -Vector2.one, Max = Vector2.one });
            }
            var page = Own(SafetyAtlas.BuildPage(tiles, mode, SafetyAtlasSize.Size256));
            bool palette = mode == SafetyAppearance.ColorOnly && !cutout;
            if (palette)
            {
                Assert.That(page.mipmapCount, Is.EqualTo(1));
                Assert.That(page.filterMode, Is.EqualTo(FilterMode.Point));
            }
            else
            {
                Assert.That(page.streamingMipmaps, Is.True);
                Assert.That(page.mipmapCount, Is.GreaterThan(1));
                Assert.That(TextureSelection.Size(page), Is.LessThan((long)page.width * page.height * 2));
            }
            var shader = Own(ShaderUtil.CreateShaderAsset(@"Shader ""Hidden/TENOR/FallbackRead"" {
Properties { _MainTex (""Page"", 2D) = ""white"" {} }
SubShader { Pass {
    ZTest Always ZWrite Off Cull Off
    CGPROGRAM
    #pragma vertex vert_img
    #pragma fragment lookup
    #pragma target 4.0
    #include ""UnityCG.cginc""
    sampler2D _MainTex;
    float _Level;
    float4 lookup(v2f_img v) : SV_Target { return tex2Dlod(_MainTex, float4(v.uv, 0, _Level)); }
    ENDCG
} }}", true));
            var sample = Own(new Material(shader));
            // Read pixels back from the actual GPU texture, including the
            // compressed and non-readable case, at the two tile extremes.
            for (int mip = 0; mip < page.mipmapCount; mip++)
            {
                int side = page.width >> mip;
                var previous = RenderTexture.active;
                var target = RenderTexture.GetTemporary(side, side, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Color32[] contents;
                try
                {
                    sample.SetFloat("_Level", mip);
                    Graphics.Blit(page, target, sample);
                    RenderTexture.active = target;
                    var image = Own(new Texture2D(side, side, TextureFormat.RGBA32, false, true));
                    image.ReadPixels(new Rect(0, 0, side, side), 0, 0, false);
                    contents = image.GetPixels32();
                }
                finally { RenderTexture.active = previous; RenderTexture.ReleaseTemporary(target); }
                for (int i = 0; i < tiles.Count; i++)
                foreach (var uv in new[] { -Vector2.one, Vector2.zero, Vector2.one })
                {
                    var coord = tiles[i].Map(uv) * side;
                    Color c = contents[(int)coord.y * side + (int)coord.x];
                    var expected = colors[i % colors.Length];
                    Assert.That(Vector3.Distance(new Vector3(c.r,c.g,c.b), new Vector3(expected.r,expected.g,expected.b)),
                        Is.LessThan(.03f), $"tile {i}, mip {mip}, {uv}");
                    Assert.That(c.a, Is.EqualTo(cutout ? .5f : 1f).Within(.03f));
                }
            }
        }
    }
}
