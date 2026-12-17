using System;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // An ordinary BC1 binding can replace a larger scalar map without
    // changing the shader, its sampler, its coordinates or its mip count.
    internal static class ScalarBlocks
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/ScalarBlocks.compute";

        internal static bool Supports(Texture2D source, TextureChannels channels, TextureMeaning meaning, BuildTarget target)
        {
            int lane = MaskLayout.Lane(channels);
            return target == BuildTarget.StandaloneWindows64 && meaning != TextureMeaning.Normal &&
                lane >= 0 && lane <= 2 && (source.width & 3) == 0 && (source.height & 3) == 0 &&
                (source.format == TextureFormat.BC7 || source.format == TextureFormat.BC5 ||
                 source.format == TextureFormat.R8 || source.format == TextureFormat.RG16 ||
                 source.format == TextureFormat.RGBA32 || source.format == TextureFormat.RGB24 ||
                 source.format == TextureFormat.ARGB32 || source.format == TextureFormat.BGRA32) &&
                SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && SystemInfo.supportsComputeShaders &&
                SystemInfo.SupportsTextureFormat(TextureFormat.DXT1);
        }

        internal static bool SupportsRed(Texture2D source, TextureChannels channels, TextureMeaning meaning) =>
            channels == TextureChannels.Red && meaning == TextureMeaning.Data && !source.isDataSRGB &&
            SystemInfo.SupportsTextureFormat(TextureFormat.BC4);

        internal static Texture2D Encode(Texture2D source, TextureChannels channels, TextureMeaning meaning,
            bool redBlock = false, int firstLevel = 0)
        {
            if (!Supports(source, channels, meaning, BuildTarget.StandaloneWindows64) ||
                redBlock && !SupportsRed(source, channels, meaning)) return null;
            if ((uint)firstLevel >= (uint)source.mipmapCount) return null;
            int width = Math.Max(1, source.width >> firstLevel);
            int height = Math.Max(1, source.height >> firstLevel);
            if (width % 4 != 0 || height % 4 != 0) return null;
            string name = redBlock ? "EncodeRed" : "Encode";
            var kernel = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            if (kernel == null || !kernel.HasKernel(name)) return null;
            var shader = Object.Instantiate(kernel);
            try
            {
                int id = shader.FindKernel(name);
                if (!shader.IsSupported(id)) return null;
                int levels = source.mipmapCount - firstLevel;
                var offsets = new int[levels + 1];
                int Columns(int level) => (Math.Max(1, width >> level) + 3) / 4;
                int Rows(int level) => (Math.Max(1, height >> level) + 3) / 4;
                for (int i = 0; i < levels; i++)
                    offsets[i + 1] = checked(offsets[i] + 2 * Columns(i) * Rows(i));
                using var output = new ComputeBuffer(offsets[levels], sizeof(uint));
                shader.SetBuffer(id, "_Blocks", output);
                shader.SetTexture(id, "_Source", source);
                shader.SetInt("_Lane", MaskLayout.Lane(channels));
                shader.SetFloat("_PeakBudget", TextureError.PeakTolerance(meaning));
                shader.SetInt("_Color", meaning == TextureMeaning.Color ? 1 : 0);
                shader.SetInt("_Convert", source.isDataSRGB && QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
                for (int level = 0; level < levels; level++)
                {
                    shader.SetInt("_Level", firstLevel + level);
                    shader.SetInt("_Width", Math.Max(1, width >> level));
                    shader.SetInt("_Height", Math.Max(1, height >> level));
                    shader.SetInt("_Start", offsets[level]);
                    // Bound each individual dispatch even on an 8K mask.
                    for (int row = 0; row < Rows(level); row += 128)
                    {
                        shader.SetInt("_BaseY", row);
                        shader.Dispatch(id, Columns(level), Math.Min(128, Rows(level) - row), 1);
                    }
                }
                var words = new uint[offsets[levels]];
                output.GetData(words);
                return NativePlanes.Upload(source, "Scalar", width, height,
                    redBlock ? TextureFormat.BC4 : TextureFormat.DXT1, levels, source.isDataSRGB, words.Length * sizeof(uint), image =>
                    {
                        for (int i = 0; i < levels; i++) image.SetPixelData(words, i, offsets[i]);
                    });
            }
            finally { Object.DestroyImmediate(shader); }
        }
    }
}
