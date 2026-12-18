using System;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // A color used in two places on one garment need not have the same
    // replacement in both places. Instead of treating either garment as
    // ground truth for the other, let both contribute to the sampled RGB.
    internal sealed class JointColorBasis
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/JointColorBasis.compute";
        private const int Triples = 18;
        private const int VectorsPerTriple = 7; // input selector plus six affine output channels
        private readonly int[] lanes;
        private readonly Vector4 scale;
        private readonly Vector4[] transform;
        private readonly bool accent;
        internal readonly ColorModel[] Models;

        private JointColorBasis(int[] lanes, Vector4 scale, Vector4[] transform, ColorModel left, ColorModel right,
            bool accent)
        {
            this.lanes = lanes;
            this.scale = scale;
            this.transform = transform;
            this.accent = accent;
            Models = new[] { left, right };
        }

        internal static bool CanEncode(Texture2D a, Texture2D b) =>
            a != null && b != null && a.format == b.format && a.graphicsFormat == b.graphicsFormat &&
            (a.format == TextureFormat.DXT1 || a.format == TextureFormat.DXT5) &&
            a.isDataSRGB && NativePlanes.Compatible(a, b) && a.filterMode != FilterMode.Point &&
            a.width >= 16 && a.height >= 16 && a.width <= 8192 && a.height <= 8192 &&
            (a.width & 3) == 0 && (a.height & 3) == 0 &&
            (long)a.width * a.height <= 4096L * 4096 && BitConverter.IsLittleEndian &&
            QualitySettings.activeColorSpace == ColorSpace.Linear &&
            SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && SystemInfo.supportsComputeShaders &&
            SystemInfo.SupportsTextureFormat(a.format);

        private static double Contrast(Vector4 a, Vector4 b) =>
            Math.Max(Math.Abs(Math.Sqrt(a.x) - Math.Sqrt(b.x)),
                Math.Max(Math.Abs(Math.Sqrt(a.y) - Math.Sqrt(b.y)), Math.Abs(Math.Sqrt(a.z) - Math.Sqrt(b.z))));

        // Two variants can be close enough for an ordinary color error
        // budget to hide the difference between them. In this case favor
        // the accent during fitting and block selection. Large recolors
        // already carry enough signal to influence the unmodified fit.
        private static bool SubtleVariation(Vector4[] left, Vector4[] right)
        {
            int n = Math.Min(64 * 64, left.Length);
            double rms = TextureError.RmsTolerance(TextureMeaning.Color);
            double peak = TextureError.PeakTolerance(TextureMeaning.Color);
            double total = 0;
            for (int i = 0; i < n; i++)
            {
                double contrast = Contrast(left[i], right[i]);
                total += contrast * contrast;
                if (contrast > peak || total > n * rms * rms) return false;
            }
            return total > 0;
        }

        // A three-channel basis can select 20 triples from six channels.
        // Two of those are the original images, handled by LearnedLayout.
        // Accumulate the common Gram matrix once. Every remaining choice
        // is a small principal submatrix with six right-hand sides.
        internal static JointColorBasis Select(Vector4[] left, Vector4[] right, TextureQualitySettings quality)
        {
            if (left.Length == 0 || left.Length > 8192 || left.Length != right.Length) return null;
            var gram = new double[7, 7];
            var x = new double[7];
            var range = new double[7];
            bool accent = SubtleVariation(left, right);
            x[0] = 1;
            for (int i = 0; i < left.Length; i++)
            {
                var a = left[i];
                var b = right[i];
                if (a.w != b.w || !SurfaceEncoding.Finite(a) || !SurfaceEncoding.Finite(b)) return null;
                x[1] = a.x; x[2] = a.y; x[3] = a.z;
                x[4] = b.x; x[5] = b.y; x[6] = b.z;
                double minimum = 1;
                for (int j = 1; j <= 6; j++)
                {
                    range[j] = Math.Max(range[j], x[j]);
                    minimum = Math.Min(minimum, x[j]);
                }
                double weight = ColorModel.PerceptualWeight(minimum);
                if (accent) weight *= 1 + 7 * Math.Min(1, Math.Max(0, (Contrast(a, b) - .02) / .04));
                for (int j = 0; j <= 6; j++)
                {
                    double v = weight * x[j];
                    for (int k = j; k <= 6; k++) gram[j, k] += v * x[k];
                }
            }
            for (int j = 0; j <= 6; j++)
            for (int k = 0; k < j; k++) gram[j, k] = gram[k, j];

            // Screen in the same perceptual space as final verification.
            // This only shortlists a proposal. Never accept from samples.
            var columns = new int[4];
            var matrix = new double[4, 10];
            var candidates = new Vector4[Triples * VectorsPerTriple];
            int count = 0;
            for (int r = 1; r <= 3; r++)
            for (int g = r + 1; g < 6; g++)
            for (int b = Math.Max(4, g + 1); b <= 6; b++)
            {
                columns[1] = r; columns[2] = g; columns[3] = b;
                for (int i = 0; i < 4; i++)
                {
                    for (int j = 0; j < 4; j++) matrix[i, j] = gram[columns[i], columns[j]];
                    if (i != 0) matrix[i, i] += ColorModel.Ridge * left.Length;
                    for (int j = 1; j <= 6; j++) matrix[i, j + 3] = gram[columns[i], j];
                }
                if (!ColorModel.Solve(matrix, 4, 10)) continue;
                int start = count++ * VectorsPerTriple;
                candidates[start] = new Vector4(r - 1, g - 1, b - 1, 0);
                for (int j = 0; j < 6; j++)
                    candidates[start + j + 1] = new Vector4((float)matrix[1, j + 4], (float)matrix[2, j + 4],
                        (float)matrix[3, j + 4], (float)matrix[0, j + 4]);
            }
            int best = Rank(candidates, count, left, right, quality);
            if (best < 0) return null;
            var indices = candidates[VectorsPerTriple * best];
            var map = new[] { (int)indices.x, (int)indices.y, (int)indices.z, 0 };
            var selected = new Vector4[6];
            Array.Copy(candidates, VectorsPerTriple * best + 1, selected, 0, 6);

            return ScaleForPalette(map, selected, range, accent);
        }

        private static JointColorBasis ScaleForPalette(int[] map, Vector4[] selected, double[] range, bool accent)
        {
            // RGB565 has one more bit in green. Give it to the channel
            // with the greatest influence on either reconstructed color.
            int green = 0;
            float greatest = -1;
            for (int i = 0; i < 3; i++)
            {
                float influence = 0;
                foreach (var row in selected) influence = Math.Max(influence, Math.Abs(row[i]));
                if (influence > greatest || influence == greatest && map[i] % 3 == 1)
                {
                    greatest = influence;
                    green = i;
                }
            }
            var scale = Vector4.one;
            (map[1], map[green]) = (map[green], map[1]);
            for (int i = 0; i < 3; i++)
            {
                // Expand narrow ranges before block quantization. Reserve
                // headroom for extrema missed by the stratified sample.
                float span = (float)Math.Min(1, range[map[i] + 1] * 1.11 + .01);
                scale[i] = 1 / span;
            }
            for (int j = 0; j < 6; j++)
            {
                var row = selected[j];
                (row[1], row[green]) = (row[green], row[1]);
                selected[j] = new Vector4(row.x / scale.x, row.y / scale.y, row.z / scale.z, row.w);
            }
            var l = ColorModel.FromRows(selected[0], selected[1], selected[2]);
            var h = ColorModel.FromRows(selected[3], selected[4], selected[5]);
            return l == null || h == null ? null : new JointColorBasis(map, scale, selected, l, h, accent);
        }

        // Score all channel triples in one dispatch. The top grid and the
        // reduced grids have different densities. Keep their batch maxima
        // separate so a large flat background cannot bury a bad small mip.
        private static int Rank(Vector4[] candidates, int count, Vector4[] left, Vector4[] right,
            TextureQualitySettings quality)
        {
            if (count == 0) return -1;
            var shader = CreateShader("Rank", out int kernel);
            if (shader == null) return -1;
            try
            {
                const int gridSize = 256;
                int grids = (left.Length + gridSize - 1) / gridSize;
                using var inputs = new ComputeBuffer(2 * left.Length, sizeof(float) * 4);
                using var scores = new ComputeBuffer(grids * count, sizeof(float) * 2);
                inputs.SetData(left, 0, 0, left.Length);
                inputs.SetData(right, 0, left.Length, right.Length);
                shader.SetBuffer(kernel, "_Training", inputs);
                shader.SetBuffer(kernel, "_Errors", scores);
                shader.SetInt("_Points", left.Length);
                shader.SetInt("_Grids", grids);
                shader.SetVectorArray("_Candidates", candidates);
                shader.Dispatch(kernel, grids, count, 1);
                var metrics = new Vector2[grids * count];
                scores.GetData(metrics);

                float peak = TextureError.PeakTolerance(TextureMeaning.Color);
                float rms = TextureError.RmsTolerance(TextureMeaning.Color);
                float best = quality.ImageError;
                int index = -1;
                for (int i = 0; i < count; i++)
                {
                    float worst = 0;
                    for (int j = 0; j < grids; j++)
                    {
                        Vector2 grid = metrics[i * grids + j];
                        worst = Math.Max(worst, Math.Max(grid.x / rms, grid.y / peak));
                    }
                    if (!(worst < best)) continue;
                    best = worst;
                    index = i;
                }
                return index;
            }
            finally { Object.DestroyImmediate(shader); }
        }

        private static ComputeShader CreateShader(string name, out int kernel)
        {
            var program = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            kernel = program != null && program.HasKernel(name) ? program.FindKernel(name) : -1;
            return kernel >= 0 && program.IsSupported(kernel) ? Object.Instantiate(program) : null;
        }

        internal Texture2D Encode(Texture2D a, Texture2D b, int firstMip = 0)
        {
            if (!CanEncode(a, b) || (uint)firstMip >= a.mipmapCount) return null;
            var shader = CreateShader("Encode", out int kernel);
            if (shader == null) return null;
            try
            {
                int levels = a.mipmapCount - firstMip;
                int width = Math.Max(1, a.width >> firstMip);
                int height = Math.Max(1, a.height >> firstMip);
                int Columns(int level) => (Math.Max(1, width >> level) + 3) / 4;
                int Rows(int level) => (Math.Max(1, height >> level) + 3) / 4;
                var offsets = new int[levels + 1];
                for (int i = 0; i < levels; i++)
                    offsets[i + 1] = checked(offsets[i] + Columns(i) * Rows(i) * 2);
                using var output = new ComputeBuffer(offsets[levels], sizeof(uint));
                shader.SetTexture(kernel, "_A", a);
                shader.SetTexture(kernel, "_B", b);
                shader.SetBuffer(kernel, "_Blocks", output);
                shader.SetVectorArray("_Transform", transform);
                shader.SetVector("_Scale", scale);
                shader.SetInts("_Lane", lanes);
                shader.SetInt("_Accent", accent ? 1 : 0);
                for (int i = 0; i < levels; i++)
                {
                    shader.SetInt("_Width", Math.Max(1, width >> i));
                    shader.SetInt("_Height", Math.Max(1, height >> i));
                    shader.SetInt("_Mip", firstMip + i);
                    shader.SetInt("_Start", offsets[i]);
                    int rows = Rows(i);
                    for (int y = 0; y < rows; y += 64)
                    {
                        shader.SetInt("_BaseY", y);
                        shader.Dispatch(kernel, Columns(i), Math.Min(64, rows - y), 1);
                    }
                }
                var words = new uint[offsets[levels]];
                output.GetData(words);
                var data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
                // BC3 color blocks use the same four-color palette. Keep
                // the original alpha bytes, including every hand-made mip.
                if (a.format == TextureFormat.DXT5)
                {
                    var original = TextureMipChain.Read(a);
                    if (original == null || original.RemainingBytes(firstMip) != 2 * data.Length) return null;
                    var full = original.Data.Slice(original.Bytes - 2 * data.Length).ToArray();
                    for (int i = 0; i < data.Length; i += 8)
                        data.Slice(i, 8).CopyTo(full.AsSpan(2 * i + 8, 8));
                    return NativePlanes.Upload(a, "Joint colors", width, height, a.format, levels, true,
                        full.Length, t => t.LoadRawTextureData(full));
                }
                return NativePlanes.Upload(a, "Joint colors", width, height, a.format, levels, true,
                    data.Length, t =>
                    {
                        for (int level = 0; level < levels; level++) t.SetPixelData(words, level, offsets[level]);
                    });
            }
            finally { Object.DestroyImmediate(shader); }
        }
    }
}
