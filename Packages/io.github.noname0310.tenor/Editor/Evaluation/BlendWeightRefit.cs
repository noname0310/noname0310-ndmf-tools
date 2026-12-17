using System;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // A second proposal for a failed spatial reduction, never a weaker
    // acceptance test. The original texture and the lower mips are read-only.
    internal static class BlendWeightRefit
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/BlendWeightRefit.compute";

        internal static bool Eligible(Texture2D source, BuildTarget target, SurfaceProfile readers,
            TextureFeatures features, bool nativeOnly)
        {
            // Only explicit, unanimous blend-weight declarations with proven
            // filtering qualify. A binary-looking weight must still pass the
            // same strong boundary check as any other mask.
            return !nativeOnly && readers.BlendWeight && !readers.Main &&
                readers.Role != SurfaceRole.Normal && features.Opaque && features.MaskLike &&
                target == BuildTarget.StandaloneWindows64 && BitConverter.IsLittleEndian &&
                (source.format == TextureFormat.DXT1 || source.format == TextureFormat.DXT1Crunched) &&
                source.wrapModeU == TextureWrapMode.Repeat && source.wrapModeV == TextureWrapMode.Repeat &&
                source.filterMode != FilterMode.Point && source.mipMapBias == 0 &&
                QualitySettings.activeColorSpace == ColorSpace.Linear &&
                SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && SystemInfo.supportsComputeShaders;
        }

        internal static bool NearBoundary(TextureError e, TextureQualitySettings quality, int skip)
        {
            float scale = SurfaceProfile.QualityScale(quality);
            return (skip == 1 || skip == 2) && e.LostBoundary > .28f*scale && e.LostBoundary <= .45f*scale &&
                e.Boundaries < .02f && e.Outliers < .04f && !e.LosesCoverage(quality);
        }

        internal static bool Balanced(double original, double fitted, int count)
        {
            if (!(original >= 0 && original <= count && fitted >= 0 && fitted <= count)) return false;
            return Math.Abs(original-fitted) <= .08 * Math.Min(original,count-original);
        }

        private static bool CheckWeights(ComputeShader shader, int kernel, Texture2D source, Texture2D image)
        {
            var data = new Vector4[128];
            using var sums = new ComputeBuffer(data.Length,16);
            shader.SetTexture(kernel,"_Source",source);
            shader.SetTexture(kernel,"_Fitted",image);
            shader.SetBuffer(kernel,"_Sums",sums);
            shader.Dispatch(kernel,64,1,1);
            sums.GetData(data);
            for (int c = 0; c < 3; c++)
            {
                double before = 0, after = 0;
                for (int i = 0; i < 64; i++)
                {
                    before += data[i][c];
                    after += data[i+64][c];
                }
                if (!Balanced(before,after,image.width*image.height)) return false;
            }
            return true;
        }

        internal static bool Fit(Texture2D source, Texture2D image, int skip)
        {
            // The repeat seam must be bipartite on both axes. Equal parity
            // tiles never read one another, including across the wrap.
            int w = image.width, h = image.height;
            if (image == source || !image.isReadable || image.format != TextureFormat.DXT1 ||
                w < 16 || h < 16 || w > 1024 || h > 1024 || (w & 7) != 0 || (h & 7) != 0 ||
                (w << skip) != source.width || (h << skip) != source.height ||
                image.graphicsFormat != source.graphicsFormat || image.mipmapCount != source.mipmapCount-skip)
                return false;
            var asset = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            if (asset == null || !asset.HasKernel("Fit") || !asset.HasKernel("SumWeights")) return false;
            var shader = Object.Instantiate(asset);
            try
            {
                int fit = shader.FindKernel("Fit"), sum = shader.FindKernel("SumWeights");
                if (!shader.IsSupported(fit) || !shader.IsSupported(sum)) return false;
                var words = image.GetPixelData<uint>(0);
                if (words.Length != w*h/8) return false;
                using var blocks = new ComputeBuffer(words.Length,sizeof(uint));
                blocks.SetData(words);
                shader.SetInt("_Columns",w/4);
                shader.SetInt("_Rows",h/4);
                shader.SetInt("_Skip",skip);
                shader.SetInt("_Srgb",source.isDataSRGB ? 1 : 0);
                shader.SetTexture(fit,"_Source",source);
                shader.SetBuffer(fit,"_Blocks",blocks);
                // A full pass at a coarse step, then one at the spacing
                // of adjacent five-bit endpoint values.
                for (int pass = 0; pass < 2; pass++)
                {
                    shader.SetInt("_SearchStep",pass == 0 ? 12 : 8);
                    for (int parity = 0; parity < 4; parity++)
                    {
                        shader.SetInt("_Parity",parity);
                        for (int row = 0; row < h/8; row += 32)
                        {
                            shader.SetInt("_FirstRow",row);
                            shader.Dispatch(fit,w/8,Math.Min(32,h/8-row),1);
                        }
                    }
                }
                var result = new uint[words.Length];
                blocks.GetData(result);
                image.SetPixelData(result,0);
                image.Apply(false,false);
                return CheckWeights(shader,sum,source,image);
            }
            finally { Object.DestroyImmediate(shader); }
        }
    }
}
