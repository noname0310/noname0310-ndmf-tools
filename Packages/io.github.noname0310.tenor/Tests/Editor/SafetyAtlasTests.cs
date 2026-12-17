using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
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
