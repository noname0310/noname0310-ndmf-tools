using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    internal static class NativeBlocks
    {
        internal static bool Accepts(Texture2D source, TextureMeaning meaning, BuildTarget target)
        {
            if (meaning == TextureMeaning.Normal ||
                (source.width & 3) != 0 || (source.height & 3) != 0) return false;
            if (target != BuildTarget.StandaloneWindows64 && target != BuildTarget.Android && target != BuildTarget.iOS)
                return false;
            return source.format == TextureFormat.RGBA32 || source.format == TextureFormat.RGB24 ||
                source.format == TextureFormat.ARGB32 || source.format == TextureFormat.BGRA32;
        }

        // Crunch is a disk encoding. Its CPU bytes are not a BC mip
        // chain. Decode the selected levels on the GPU and validate the
        // editor's native encoder against every actual source level.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/texture-compression-formats.html
        internal static Texture2D ResizeCrunch(TextureMetrics metrics, Texture2D source, int max, BuildTarget target,
            TextureQualitySettings quality, TextureMeaning meaning, TextureChannels channels, AlphaThresholds thresholds,
            SurfaceProfile profile, out EncodingCost selected, bool refit = false)
        {
            selected = default;
            if (target != BuildTarget.StandaloneWindows64 || max < 1 ||
                source.format != TextureFormat.DXT1Crunched && source.format != TextureFormat.DXT5Crunched)
                return null;
            var format = source.format == TextureFormat.DXT1Crunched ? TextureFormat.DXT1 : TextureFormat.DXT5;
            if (!SystemInfo.SupportsTextureFormat(format)) return null;
            long bytes = TextureSelection.Size(source);
            Texture2D best = null;
            double score = 1d;
            try
            {
                for (int level = max; level >= 1; level--)
                {
                    int w = source.width >> level, h = source.height >> level;
                    if ((w & 3) != 0 || (h & 3) != 0 || w < 4 || h < 4) continue;
                    if (1.0 / (1 << (2 * level)) >= score) continue;
                    var test = metrics.Error(source, source, meaning, 0, level, thresholds, channels);
                    bool failed = Mathf.Min(test.Risk(quality,meaning), profile.Risk(quality,meaning,test,thresholds)) > 1;
                    if (failed && !(refit && BlendWeightRefit.NearBoundary(test,quality,level))) continue;
                    var image = new Texture2D(w,h,TextureFormat.RGBA32,source.mipmapCount-level,!source.isDataSRGB)
                    {
                        name = source.name, anisoLevel = source.anisoLevel, mipMapBias = source.mipMapBias,
                        wrapModeU = source.wrapModeU, wrapModeV = source.wrapModeV, wrapModeW = source.wrapModeW,
                        filterMode = source.filterMode
                    };
                    try
                    {
                        if (source.ignoreMipmapLimit) image.ignoreMipmapLimit = true;
                        var pixels = metrics.CollectMasks(new[] { source,source,source,source }, new[] { 0,1,2,3 }, image, level);
                        EditorUtility.CompressTexture(image,format,TextureCompressionQuality.Best);
                        image.Apply(false,false);
                        if (image.format != format || image.graphicsFormat != source.graphicsFormat ||
                            image.mipmapCount != source.mipmapCount-level || image.isDataSRGB != source.isDataSRGB) continue;
                        float risk = 0;
                        SurfaceProfile.OmittedLevels omitted = default;
                        // Validate the retained chain first. If its largest
                        // mip changes, the dropped levels must see that change.
                        int offset = 0;
                        for (int step = 0; step < source.mipmapCount && risk <= 1; step++)
                        {
                            int i = (step + level) % source.mipmapCount;
                            int mip = Mathf.Max(0,i-level);
                            var e = metrics.Error(source,image,meaning,i,mip,thresholds,channels);
                            float r = e.Risk(quality,meaning);
                            if (i < level)
                            {
                                if (omitted.Reject(profile, quality, i, e.Outliers, e.Rms, e.LostBoundary))
                                {
                                    risk = float.PositiveInfinity;
                                    break;
                                }
                                r = Mathf.Min(r,profile.Risk(quality,meaning,e,thresholds,i));
                                if (r > 1 && i == 0 && refit && BlendWeightRefit.NearBoundary(e,quality,level))
                                {
                                    // The tail has already passed. Recheck the
                                    // changed top block and every omitted level.
                                    float next = NativeMipRefit.Assess(metrics,source,image,level,quality,
                                        meaning,channels,thresholds,profile);
                                    risk = Mathf.Max(risk,next);
                                    break;
                                }
                            }
                            else
                            {
                                int count = Mathf.Max(1,w >> mip) * Mathf.Max(1,h >> mip);
                                for (int attempt = 0; r > 1 && attempt < 2; attempt++)
                                {
                                    var weights = attempt == 0 ? BlockPaletteFit.Weights.Fractional :
                                        BlockPaletteFit.Weights.FixedPoint;
                                    if (!BlockPaletteFit.TryRefit(image,mip,pixels.Slice(offset,count),thresholds,weights))
                                        break;
                                    e = metrics.Error(source,image,meaning,i,mip,thresholds,channels);
                                    r = e.Risk(quality,meaning);
                                }
                                offset += count;
                            }
                            risk = Mathf.Max(risk,r);
                        }
                        var trial = new EncodingCost(TextureSelection.Size(image),risk,1);
                        double rank = trial.ImageScore(bytes,quality);
                        if (rank >= score) continue;
                        if (best != null) Object.DestroyImmediate(best);
                        score = rank;
                        selected = trial;
                        best = image;
                        image = null;
                    }
                    finally { if (image != null) Object.DestroyImmediate(image); }
                }
                var answer = best;
                best = null;
                return answer;
            }
            finally { if (best != null) Object.DestroyImmediate(best); }
        }

        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/EditorUtility.CompressTexture.html
        internal static Texture2D Encode(Texture2D source, TextureMipChain raw, int level, bool opaque, BuildTarget target)
        {
            int w = source.width >> level, h = source.height >> level;
            if ((w & 3) != 0 || (h & 3) != 0) return null;
            var format = target == BuildTarget.StandaloneWindows64 ?
                (opaque ? TextureFormat.DXT1 : TextureFormat.BC7) : TextureFormat.ASTC_6x6;
            if (!SystemInfo.SupportsTextureFormat(format)) return null;
            var result = raw.CopyFrom(level);
            try
            {
                EditorUtility.CompressTexture(result, format, TextureCompressionQuality.Normal);
                if (result.format != format || result.isDataSRGB != source.isDataSRGB ||
                    result.mipmapCount != source.mipmapCount - level) return null;
                result.Apply(false, false);
                var value = result;
                result = null;
                return value;
            }
            finally { if (result != null) Object.DestroyImmediate(result); }
        }
    }
}
