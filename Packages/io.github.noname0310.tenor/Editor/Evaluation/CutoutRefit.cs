using System;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // A candidate for a fixed cutout that loses a boundary at half size.
    // An uncertain shader or alpha threshold never enters this search.
    internal static class CutoutRefit
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/CutoutRefit.compute";

        internal static bool Eligible(Texture2D source, BuildTarget target, SurfaceProfile profile,
            TextureMeaning meaning, TextureChannels channels, AlphaThresholds threshold, bool nativeOnly)
        {
            float value = threshold.Values.x;
            return !nativeOnly && profile.Main && profile.Role == SurfaceRole.Color &&
                meaning == TextureMeaning.Color && (channels & TextureChannels.Alpha) != 0 &&
                !threshold.Continuous && value > 0f && value < 1f &&
                threshold.Values.Equals(Vector4.one * value) &&
                source.format == TextureFormat.DXT5 && source.width%8 == 0 && source.height%8 == 0 &&
                source.width <= 4096 && source.height <= 4096 && source.mipmapCount > 1 &&
                source.wrapModeU == TextureWrapMode.Repeat && source.wrapModeV == TextureWrapMode.Repeat &&
                source.filterMode == FilterMode.Bilinear && source.mipMapBias == 0 &&
                target == BuildTarget.StandaloneWindows64 && BitConverter.IsLittleEndian &&
                QualitySettings.activeColorSpace == ColorSpace.Linear &&
                SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && SystemInfo.supportsComputeShaders;
        }

        internal static bool Fit(Texture2D source, Texture2D image, float cutoff)
        {
            int w = image.width, h = image.height;
            if (image == source || !image.isReadable || w%4 != 0 || h%4 != 0 || w*2 != source.width || h*2 != source.height ||
                image.format != TextureFormat.DXT5) return false;
            var program = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            if (!program || !program.HasKernel("Project") || !program.HasKernel("Seed") || !program.HasKernel("Refit")) return false;
            var shader = Object.Instantiate(program);
            try
            {
                int start = shader.FindKernel("Seed"), step = shader.FindKernel("Project"), final = shader.FindKernel("Refit");
                if (!shader.IsSupported(start) || !shader.IsSupported(step) || !shader.IsSupported(final)) return false;
                var words = image.GetPixelData<uint>(0);
                if (words.Length != w*h/4) return false;

                using var a = new ComputeBuffer(w*h,sizeof(float));
                using var b = new ComputeBuffer(w*h,sizeof(float));
                using var blocks = new ComputeBuffer(words.Length,sizeof(uint));
                blocks.SetData(words);
                shader.SetInt("_Width",w);
                shader.SetInt("_Height",h);
                shader.SetFloat("_Cut",cutoff);
                int cols = (w+7)/8, rows = (h+7)/8;
                shader.SetTexture(start,"_Source",source);
                shader.SetBuffer(start,"_Next",a);
                shader.Dispatch(start,cols,rows,1);
                shader.SetTexture(step,"_Source",source);
                var input = a;
                var output = b;
                // A bounded number of projected gradient steps. Ping-pong
                // buffers keep all reads on the previous solution.
                for (int i = 0; i < 12; i++)
                {
                    shader.SetBuffer(step,"_Current",input);
                    shader.SetBuffer(step,"_Next",output);
                    shader.Dispatch(step,cols,rows,1);
                    (input,output) = (output,input);
                }
                shader.SetTexture(final,"_Source",source);
                shader.SetBuffer(final,"_Current",input);
                shader.SetBuffer(final,"_Blocks",blocks);
                shader.Dispatch(final,(w+31)/32,(h+31)/32,1);
                var result = new uint[words.Length];
                blocks.GetData(result);
                image.SetPixelData(result,0);
                image.Apply(false,false);
                return true;
            }
            finally { Object.DestroyImmediate(shader); }
        }
    }
}
