using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEditor;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    internal enum TextureMeaning { Data, Color, Normal }

    internal readonly struct TextureFeatures
    {
        internal readonly float Detail, Edge, Contrast, Spectrum, Entropy, Peak, Complexity;
        internal readonly bool Opaque, MaskLike, BinaryLike;
        internal TextureFeatures(Vector4 sums, Vector4 spatial, Vector4 peaks, Vector4 distribution, int blocks)
        {
            float n = Mathf.Max(1, sums.w);
            Edge = sums.x / n;
            Detail = sums.y / n;
            Contrast = Mathf.Sqrt(Mathf.Max(0, spatial.w / n - sums.z * sums.z / (n * n)));
            Spectrum = Mathf.Sqrt(spatial.y / n);
            Entropy = spatial.z / blocks;
            Peak = Mathf.Max(peaks.x, peaks.y);
            Opaque = peaks.z <= 0;
            BinaryLike = distribution.z >= .94f * n;
            MaskLike = BinaryLike || distribution.x < .018f * n && distribution.y < .025f * n;
            // Spatial structure, spectral energy and local contrast contribute
            // independently. A small, very sharp island also gets a vote.
            float local = Mathf.Clamp01(Mathf.Sqrt(spatial.x / n) * 6f);
            Complexity = .22f * Mathf.Clamp01(Edge * 12f) + .23f * Mathf.Clamp01(Detail * 20f) +
                .20f * Mathf.Clamp01(Spectrum * 24f) + .10f * local + .09f * Mathf.Clamp01(Entropy * 2f) +
                .06f * Mathf.Clamp01(Contrast * 4f) + .10f * Mathf.Clamp01(Peak);
        }

        // Estimate in octave space. The estimate orders attempts, never
        // authorizes an encoding without comparison to the decoded result.
        internal int FirstLevel(TextureQualitySettings quality, int maximum)
        {
            float complexity = Mathf.InverseLerp(.06f, .60f, Complexity);
            float top = quality.ImageMipReduction;
            return Mathf.Clamp(Mathf.RoundToInt(top * (1 - complexity)), 0, maximum);
        }
    }

    // One texture can drive several cutout materials. A single statistic
    // counts the union of coverage changes, independent of traversal order.
    internal readonly struct AlphaThresholds
    {
        internal readonly Vector4 Values;
        internal readonly bool Continuous;
        private AlphaThresholds(Vector4 values, bool continuous)
        {
            Values = values;
            Continuous = continuous;
        }

        internal static AlphaThresholds All => new(Vector4.zero, true);
        public static implicit operator AlphaThresholds(float threshold) =>
            new AlphaThresholds(Vector4.zero, false).With(threshold);

        internal AlphaThresholds With(float value)
        {
            if (Continuous || float.IsNaN(value) || float.IsInfinity(value)) return All;
            // Supported surface formats have UNorm alpha. For a >= test
            // neither original nor reconstructed alpha can cross these fixed
            // bounds. They need no lane. Animated cutoffs still use All.
            if (value <= 0f || value > 1f) return this;
            if (Values[0] == 0f) return new AlphaThresholds(Vector4.one * value, false);
            var copy = Values;
            for (int i = 0; i < 4; i++) if (copy[i] == value) return this;
            for (int i = 3; i > 0; i--)
            {
                if (copy[i] != copy[0]) continue;
                copy[i] = value;
                return new AlphaThresholds(copy, false);
            }
            // More thresholds than vector lanes, or a continuously animated
            // cutoff, conservatively make every change in alpha observable.
            return All;
        }
    }

    internal readonly struct TextureError
    {
        internal readonly float Rms, Alpha, Peak, PeakAlpha, PeakWeight, Coverage, Boundaries, Outliers;
        internal readonly float LostCoverage, LostBoundary, SmallDetailLoss;
        private readonly bool changedDynamicAlpha;

        internal TextureError(Vector4 sums, Vector4 spatial, Vector4 maxima, Vector4 above,
            Vector4 strong, Vector4 occupancy, Vector4 crossings, bool continuousCutoff = false, float smallDetailLoss = 0)
        {
            SmallDetailLoss = smallDetailLoss;
            changedDynamicAlpha = continuousCutoff && maxima.y > 0;
            Rms = Mathf.Sqrt(sums.x / Mathf.Max(1, sums.y));
            Alpha = Mathf.Sqrt(sums.z / Mathf.Max(1, sums.w));
            Peak = maxima.x;
            PeakAlpha = maxima.y;
            PeakWeight = maxima.z;
            Coverage = spatial.x / Mathf.Max(1, sums.w);
            Boundaries = spatial.y / Mathf.Max(1, sums.w);
            Outliers = spatial.z / Mathf.Max(1, sums.w);
            // Charge boundary drift relative to the smaller side of a cutout.
            // Constant lanes do not dilute a small independent mask.
            LostCoverage = 0;
            LostBoundary = 0;
            for (int i = 0; i < 4; i++)
            {
                float minority = Mathf.Min(above[i], sums.w - above[i]);
                LostBoundary = Mathf.Max(LostBoundary, strong[i] / Mathf.Max(1, minority));
                float coverage = Mathf.Min(occupancy[i], sums.w - occupancy[i]);
                LostCoverage = Mathf.Max(LostCoverage, crossings[i] / Mathf.Max(1,coverage));
            }
        }

        internal static float PeakTolerance(TextureMeaning meaning) =>
            meaning == TextureMeaning.Normal ? .16f : meaning == TextureMeaning.Color ? .21f : .125f;

        // The block encoder and surface error model can each qualify a
        // candidate. Neither may erase a small cutout or change alpha
        // under an animated threshold, even by a single code step.
        internal bool LosesCoverage(TextureQualitySettings quality) =>
            changedDynamicAlpha || LostCoverage > .16f * SurfaceProfile.QualityScale(quality);

        internal static float RmsTolerance(TextureMeaning meaning) =>
            meaning == TextureMeaning.Normal ? .027f : meaning == TextureMeaning.Color ? .023f : .015f;

        internal static float ErrorScale(TextureQualitySettings quality) =>
            quality.ImageError;

        internal float Risk(TextureQualitySettings quality, TextureMeaning meaning)
        {
            if (LosesCoverage(quality) || SmallDetailLoss > quality.SmallDetailLoss) return float.PositiveInfinity;
            // The largest normalized defect controls eligibility. A tiny
            // missing decal cannot be hidden by millions of identical pixels.
            float scale = ErrorScale(quality);
            float rms = RmsTolerance(meaning);
            float peak = PeakTolerance(meaning);
            float risk = Mathf.Max(Rms / rms, Peak / peak);
            risk = Mathf.Max(risk, Mathf.Max(Alpha / .012f, PeakAlpha / .112f));
            risk = Mathf.Max(risk, Mathf.Sqrt(Coverage / .0006f));
            if (meaning == TextureMeaning.Data) risk = Mathf.Max(risk, Mathf.Sqrt(Boundaries / .00075f));
            return Mathf.Max(risk, Mathf.Sqrt(Outliers / .013f)) / scale;
        }
    }

    internal sealed class TextureMetrics : IDisposable
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/TextureMetrics.compute";
        [StructLayout(LayoutKind.Sequential)]
        private struct Stats
        {
            internal Vector4 Sums, Spatial, Peaks, Above, Strong, Occupancy, Crossings;
        }

        private readonly ComputeShader shader;
        private readonly int describeRegion, compareRegion;
        private ComputeBuffer activeTiles;
        private TextureRegions.Tiles boundTiles;
        private readonly int describe, compare, compareNativeMip, reduce, trainingSamples, locate;
        private ComputeBuffer full, reduced, samples, masks, ink;
        private readonly Stats[] read = new Stats[1];
        private uint[] maskPixels;
        // Only immutable inputs from a single planning pass are memoized.
        // A later build or an edited texture always starts with fresh samples.
        private readonly Dictionary<Texture2D,Vector4[]> inputSamples, mipSamples;

        internal static TextureMetrics Create(bool cacheInputSamples = false)
        {
            if (!SystemInfo.supportsComputeShaders) return null;
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            if (shader == null) return null;
            foreach (string kernel in new[] { "Describe", "Compare", "Reduce", "TrainingSamples", "Locate", "CollectMasks" })
                if (!shader.HasKernel(kernel) || !shader.IsSupported(shader.FindKernel(kernel))) return null;
            return new TextureMetrics(shader, cacheInputSamples);
        }

        private TextureMetrics(ComputeShader source, bool cacheInputSamples)
        {
            if (cacheInputSamples)
            {
                inputSamples = new Dictionary<Texture2D,Vector4[]>();
                mipSamples = new Dictionary<Texture2D,Vector4[]>();
            }
            shader = UnityEngine.Object.Instantiate(source);
            int Optional(string name)
            {
                if (!shader.HasKernel(name)) return -1;
                int kernel = shader.FindKernel(name);
                return shader.IsSupported(kernel) ? kernel : -1;
            }
            describeRegion = Optional("DescribeRegion");
            compareRegion = Optional("CompareRegion");
            describe = shader.FindKernel("Describe");
            compare = shader.FindKernel("Compare");
            compareNativeMip = shader.HasKernel("CompareNativeMip") ? shader.FindKernel("CompareNativeMip") : compare;
            if (!shader.IsSupported(compareNativeMip)) compareNativeMip = compare;
            reduce = shader.FindKernel("Reduce");
            trainingSamples = shader.FindKernel("TrainingSamples");
            locate = shader.FindKernel("Locate");
        }

        internal RectInt Occupied(Texture2D image, int mip, out Vector4 neutral)
        {
            var stats = Run(image, null, TextureMeaning.Data, mip, 0, .5f, bounds: true);
            neutral = stats.Spatial;
            if (stats.Peaks.x == 0) return default;
            int x = Math.Max(1,image.width >> mip) - (int)stats.Peaks.z;
            int y = Math.Max(1,image.height >> mip) - (int)stats.Peaks.w;
            return new RectInt(x, y, (int)stats.Peaks.x - x, (int)stats.Peaks.y - y);
        }

        // A texel at the coarsest occupied mip fits within a single grid cell.
        internal RectInt[] OccupiedCells(Texture2D image, int last, RectInt region)
        {
            if (last < 0 || !shader.HasKernel("Footprint")) return Array.Empty<RectInt>();
            int kernel = shader.FindKernel("Footprint");
            int dx = Math.Min(image.width, Math.Max(image.width >> 5, 1 << last));
            int dy = Math.Min(image.height, Math.Max(image.height >> 5, 1 << last));
            if (!shader.IsSupported(kernel) || image.width % dx != 0 || image.height % dy != 0)
                return Array.Empty<RectInt>();
            var rows = new uint[32];
            ink ??= new ComputeBuffer(rows.Length, sizeof(uint));
            ink.SetData(rows);
            shader.SetBuffer(kernel, "_Ink", ink);
            shader.SetTexture(kernel, "_Original", image);
            for (int level = 0; level <= last; level++)
            {
                shader.SetInt("_CellWidth", Math.Max(1, dx >> level));
                shader.SetInt("_CellHeight", Math.Max(1, dy >> level));
                shader.SetInt("_OriginalLevel", level);
                shader.Dispatch(kernel, image.width / dx, image.height / dy, 1);
            }
            ink.GetData(rows);
            var result = new List<RectInt>();
            for (int y = 0; y < image.height / dy; y++)
            for (int x = 0; x < image.width / dx; x++)
            {
                if ((rows[y] & (1u << x)) == 0) continue;
                int left = Math.Max(x * dx, region.xMin), bottom = Math.Max(y * dy, region.yMin);
                int right = Math.Min((x + 1) * dx, region.xMax), top = Math.Min((y + 1) * dy, region.yMax);
                if (left >= right || bottom >= top)
                    throw new InvalidOperationException("Texture footprint disagrees with its bounds.");
                result.Add(new RectInt(left, bottom, right - left, top - bottom));
            }
            return result.ToArray();
        }

        internal Vector4[] Samples(Texture2D source) => SampleGrid(source, false, inputSamples);

        // All smaller mips together fit the same buffer as the level zero
        // signature. Only promising color families request this second read.
        internal Vector4[] SmallerMipSamples(Texture2D source) => source.mipmapCount <= 1
            ? Array.Empty<Vector4>() : SampleGrid(source, true, mipSamples);

        private Vector4[] SampleGrid(Texture2D source, bool smaller, Dictionary<Texture2D,Vector4[]> cache)
        {
            if (cache != null && cache.TryGetValue(source, out var snapshot)) return snapshot;
            int side = smaller ? 16 : 64;
            int levels = smaller ? source.mipmapCount - 1 : 1;
            int count = side * side * levels;
            if (count > 4096) throw new NotSupportedException("Unexpected mip count for texture sampling.");
            samples ??= new ComputeBuffer(4096, 16);
            shader.SetInt("_Width", source.width);
            shader.SetInt("_Height", source.height);
            shader.SetInt("_OriginalLevel", smaller ? 1 : 0);
            shader.SetTexture(trainingSamples, "_Original", source);
            shader.SetBuffer(trainingSamples, "_Samples", samples);
            shader.Dispatch(trainingSamples, side / 8, side / 8, levels);
            var points = new Vector4[count];
            samples.GetData(points, 0, 0, count);
            if (cache != null && cache.Count < 128) cache.Add(source, points);
            return points;
        }

        internal TextureFeatures Features(Texture2D source, TextureMeaning meaning,
            TextureChannels channels = TextureChannels.All, TextureRegions regions = null)
        {
            var tiles = describeRegion < 0 ? null : regions?.At(0);
            var stats = Run(source, null, meaning, 0, 0, .5f, channels: channels, tiles: tiles);
            return new TextureFeatures(stats.Sums, stats.Spatial, stats.Peaks, stats.Above,
                tiles?.Groups.Length ?? ((source.width + 7) / 8) * ((source.height + 7) / 8));
        }

        internal TextureError Error(Texture2D source, Texture2D encoded, TextureMeaning meaning, int sourceMip,
            int encodedMip, AlphaThresholds cutoff, TextureChannels channels = TextureChannels.All,
            bool nativeHalfResolution = false, Vector2 sampleOffset = default, float normalScale = 1f,
            TextureRegions regions = null)
        {
            shader.SetInt("_Decoder", 0);
            bool aligned = sampleOffset == Vector2.zero;
            shader.SetVector("_Offset", aligned ? Vector4.zero : new Vector4(sampleOffset.x,sampleOffset.y,0,1));
            bool filteredColor = aligned && nativeHalfResolution && meaning == TextureMeaning.Color &&
                (channels & TextureChannels.Rgb) == TextureChannels.Rgb && sourceMip == 0 && encodedMip == 0 &&
                source.isDataSRGB && source.graphicsFormat == encoded.graphicsFormat &&
                source.filterMode != FilterMode.Point && source.filterMode == encoded.filterMode &&
                source.width == encoded.width * 2 && source.height == encoded.height * 2;
            var stats = Run(source, encoded, meaning, sourceMip, encodedMip, cutoff,
                channels: channels, nativeHalfResolution: filteredColor, normalScale: normalScale,
                tiles: filteredColor || compareRegion < 0 ? null : regions?.At(sourceMip));
            return new TextureError(stats.Sums, stats.Spatial, stats.Peaks, stats.Above, stats.Strong,
                stats.Occupancy, stats.Crossings, cutoff.Continuous, stats.Peaks.w);
        }

        internal TextureError CompareMask(Texture2D source, Texture2D packed, TextureChannels read, int lane, int mip, bool opaque = false)
        {
            shader.SetInt("_Decoder", lane + (opaque ? 7 : 3));
            shader.SetVector("_Offset", Vector4.zero);
            var stats = Run(source, packed, TextureMeaning.Data, mip, mip, .5f, channels: read);
            return new TextureError(stats.Sums, stats.Spatial, stats.Peaks, stats.Above, stats.Strong, stats.Occupancy, stats.Crossings,
                smallDetailLoss: stats.Peaks.w);
        }

        // A single dispatch reconstructs an entire authored mip. Readback is
        // for the editor-side native block encoder, never a runtime operation.
        // Borrowed until the next collection. Also used for fitting a
        // damaged block palette without a second GPU readback.
        internal ReadOnlySpan<uint> CollectMasks(IReadOnlyList<Texture2D> inputs, int[] lanes, Texture2D raw, int firstMip = 0)
        {
            int kernel = shader.FindKernel("CollectMasks");
            if (raw.format != TextureFormat.RGBA32) throw new ArgumentException("Expected a four-byte mask layout.");
            int count = raw.GetRawTextureData<uint>().Length;
            if (masks == null || masks.count < count)
            {
                masks?.Release();
                masks = null;
                maskPixels = new uint[count];
                masks = new ComputeBuffer(count, sizeof(uint));
            }
            shader.SetTexture(kernel, "_Original", inputs[0]);
            shader.SetTexture(kernel, "_Encoded", inputs[1]);
            shader.SetTexture(kernel, "_Background", inputs.Count > 2 ? inputs[2] : inputs[0]);
            shader.SetTexture(kernel, "_Fourth", inputs.Count > 3 ? inputs[3] : inputs[0]);
            shader.SetInts("_Lanes", lanes);
            shader.SetInt("_GammaBytes", raw.isDataSRGB && QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
            shader.SetInt("_Count", inputs.Count);
            shader.SetBuffer(kernel, "_ColorBytes", masks);
            // Queue all mip levels into disjoint regions before waiting on
            // the GPU. The native encoder needs only one readback per image.
            int start = 0;
            for (int level = 0; level < raw.mipmapCount; level++)
            {
                int w = Math.Max(1, raw.width >> level), h = Math.Max(1, raw.height >> level);
                shader.SetInt("_Width", w);
                shader.SetInt("_Height", h);
                shader.SetInt("_OriginalLevel", level + firstMip);
                shader.SetInt("_MaskOffset", start);
                shader.Dispatch(kernel, (w + 7) / 8, (h + 7) / 8, 1);
                start += w * h;
            }
            if (start != count) throw new InvalidOperationException("Unexpected mask mip dimensions.");
            masks.GetData(maskPixels, 0, 0, count);
            start = 0;
            for (int level = 0; level < raw.mipmapCount; level++)
            {
                raw.SetPixelData(maskPixels, level, start);
                start += Math.Max(1, raw.width >> level) * Math.Max(1, raw.height >> level);
            }
            raw.Apply(false, false);
            return new ReadOnlySpan<uint>(maskPixels, 0, count);
        }

        internal TextureError Reconstructed(Texture2D source, Texture2D basis, ColorModel model,
            int mip, Vector4 offset, int encodedMip = -1)
        {
            shader.SetInt("_Decoder", model.Nonlinear ? 2 : 1);
            shader.SetVectorArray("_Column", model.Columns);
            shader.SetVector("_Direction", model.Direction);
            shader.SetVector("_Knot", model.Knots);
            shader.SetVector("_Offset", offset);
            var stats = Run(source, basis, TextureMeaning.Color, mip, encodedMip < 0 ? mip : encodedMip, .5f);
            return new TextureError(stats.Sums, stats.Spatial, stats.Peaks, stats.Above, stats.Strong, stats.Occupancy, stats.Crossings,
                smallDetailLoss: stats.Peaks.w);
        }

        // Read a specific authored mip without the texture's runtime LOD bias.
        // The source and all replacement textures retain their sampler states.
        private static int MipSampling(Texture2D image)
        {
            if (image.mipMapBias == 0) return 0;
            int mode = image.filterMode == FilterMode.Point ? 1 : 2;
            return mode | ((int)image.wrapModeU << 2) | ((int)image.wrapModeV << 4);
        }

        private Stats Run(Texture2D source, Texture2D encoded, TextureMeaning meaning, int sourceMip,
            int encodedMip, AlphaThresholds cutoff, bool bounds = false, TextureChannels channels = TextureChannels.All,
            bool nativeHalfResolution = false, float normalScale = 1f, TextureRegions.Tiles tiles = null)
        {
            int w = Math.Max(1, source.width >> sourceMip), h = Math.Max(1, source.height >> sourceMip);
            int columns = (w + 7) / 8, rows = (h + 7) / 8;
            int count = checked(columns * rows);
            if (count > 1024 * 1024) throw new NotSupportedException("texture exceeds measurement capacity");
            if (tiles != null)
            {
                if (tiles.Width != w || tiles.Height != h) throw new ArgumentException("Invalid texture region dimensions.");
                count = tiles.Groups.Length;
                columns = Math.Min(count,16384);
                rows = (count+columns-1)/columns;
            }
            if (full == null || full.count < count)
            {
                full?.Release();
                reduced?.Release();
                full = new ComputeBuffer(count, Marshal.SizeOf<Stats>());
                reduced = new ComputeBuffer((count + 63) / 64, Marshal.SizeOf<Stats>());
            }
            int kernel = bounds ? locate : encoded == null ? describe : nativeHalfResolution ? compareNativeMip : compare;
            if (tiles != null)
            {
                kernel = encoded == null ? describeRegion : compareRegion;
                if (!ReferenceEquals(tiles,boundTiles))
                {
                    if (activeTiles == null || activeTiles.count < count)
                    {
                        activeTiles?.Release();
                        activeTiles = new ComputeBuffer(count,sizeof(uint));
                    }
                    activeTiles.SetData(tiles.Groups);
                    boundTiles = tiles;
                }
                shader.SetBuffer(kernel,"_ActiveTiles",activeTiles);
                shader.SetInt("_Count",count);
            }
            shader.SetInt("_Meaning", (int)meaning);
            shader.SetFloat("_NormalScale", normalScale);
            shader.SetVector("_ReadChannels", new Vector4(
                (channels & TextureChannels.Red) != 0 ? 1 : 0, (channels & TextureChannels.Green) != 0 ? 1 : 0,
                (channels & TextureChannels.Blue) != 0 ? 1 : 0, (channels & TextureChannels.Alpha) != 0 ? 1 : 0));
            shader.SetInt("_Width", w);
            shader.SetInt("_Height", h);
            shader.SetInt("_OriginalLevel", sourceMip);
            shader.SetInt("_EncodedLevel", encodedMip);
            if (encoded != null)
            {
                shader.SetInt("_MatchingGrid", Math.Max(1,encoded.width >> encodedMip) == w &&
                    Math.Max(1,encoded.height >> encodedMip) == h ? 1 : 0);
                shader.SetInt("_SourceSampling", MipSampling(source));
                shader.SetInt("_CandidateSampling", MipSampling(encoded));
            }
            shader.SetInt("_Columns", columns);
            shader.SetVector("_Cutoffs", cutoff.Values);
            shader.SetInt("_ContinuousCutoff", cutoff.Continuous ? 1 : 0);
            shader.SetTexture(kernel, "_Original", source);
            if (encoded != null) shader.SetTexture(kernel, "_Encoded", encoded);
            shader.SetBuffer(kernel, "_Summary", full);
            shader.Dispatch(kernel, columns, rows, 1);
            var src = full;
            var dst = reduced;
            while (count > 1)
            {
                shader.SetInt("_Count", count);
                shader.SetBuffer(reduce, "_Partial", src);
                shader.SetBuffer(reduce, "_Summary", dst);
                count = (count + 63) / 64;
                shader.Dispatch(reduce, count, 1, 1);
                (src, dst) = (dst, src);
            }
            src.GetData(read, 0, 0, 1);
            var item = read[0];
            // Comparison kernels reserve peaks.w for maximum local contrast
            // loss and count invalid samples in the otherwise unused spatial.w.
            float invalid = bounds ? item.Sums.x : encoded != null ? item.Spatial.w : item.Peaks.w;
            if (invalid > 0 || !SurfaceEncoding.Finite(item.Sums) || !SurfaceEncoding.Finite(item.Spatial) ||
                !SurfaceEncoding.Finite(item.Peaks) || !SurfaceEncoding.Finite(item.Above) ||
                !SurfaceEncoding.Finite(item.Strong) || !SurfaceEncoding.Finite(item.Occupancy) ||
                !SurfaceEncoding.Finite(item.Crossings) || item.Sums.w != (tiles?.Pixels ?? w*h))
                throw new InvalidOperationException("invalid texture evaluation");
            return item;
        }

        public void Dispose()
        {
            full?.Release();
            reduced?.Release();
            samples?.Release();
            masks?.Release();
            ink?.Release();
            activeTiles?.Release();
            UnityEngine.Object.DestroyImmediate(shader);
        }
    }
}
