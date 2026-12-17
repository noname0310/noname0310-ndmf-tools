using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    internal static class AtlasPixelWriter
    {
        private const string Path = "Packages/io.github.noname0310.tenor/Editor/Evaluation/AtlasTexels.compute";

        private static int Wrap(TextureWrapMode mode) => mode switch
        {
            TextureWrapMode.Repeat => 0,
            TextureWrapMode.Clamp => 1,
            TextureWrapMode.Mirror => 2,
            TextureWrapMode.MirrorOnce => 3,
            _ => throw new NotSupportedException("unrecognized wrap mode")
        };

        private static bool Aligned(AtlasPixelLayout.Tile tile, int mask)
        {
            var src = tile.Source;
            var dst = tile.Destination;
            return ((src.x | src.y | dst.x | dst.y | dst.width | dst.height) & mask) == 0;
        }

        // A different codec cannot reuse native blocks. Limit any color
        // refit to exact 2x2 or 4x4 footprints on a reduced base level.
        // Authored lower mips and images kept at full size always copy.
        private static bool CanRefit(Texture2D image, int mip, TextureFormat destination)
        {
            if (mip != 1 && mip != 2 || image.filterMode == FilterMode.Point || !image.isDataSRGB ||
                image.format == destination || QualitySettings.activeColorSpace != ColorSpace.Linear ||
                ((image.width | image.height) & ((1 << mip)-1)) != 0) return false;
            return image.format is TextureFormat.DXT1 or TextureFormat.DXT5
                or TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched;
        }

        internal static uint[] Raster(IReadOnlyList<AtlasPixelLayout.Tile> tiles, int width, int height,
            int padding, TextureFormat destination)
        {
            if (!SystemInfo.supportsComputeShaders) return null;
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(Path);
            if (shader == null) return null;
            int clear = shader.FindKernel("ClearPage"), copy = shader.FindKernel("WriteTile"),
                reduce = shader.FindKernel("ReducePage");
            if (!shader.IsSupported(clear) || !shader.IsSupported(copy) || !shader.IsSupported(reduce)) return null;
            int count = 0;
            for (int i = 0; (width >> i) > 0 || (height >> i) > 0; i++)
                count += Math.Max(1,width >> i) * Math.Max(1,height >> i);
            using var pixels = new ComputeBuffer(count, 4);
            using var filled = new ComputeBuffer(count, 4);
            foreach (int kernel in new[] {clear, copy, reduce})
            {
                shader.SetBuffer(kernel, "_Pixels", pixels);
                shader.SetBuffer(kernel, "_Occupied", filled);
            }
            shader.SetInt("_Linear", QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
            int start = 0, previous = 0;
            var v = new int[4];
            void Set(string key, int x, int y, int a, int b)
            {
                v[0]=x; v[1]=y; v[2]=a; v[3]=b;
                shader.SetInts(key, v);
            }
            for (int level = 0; start < count; level++)
            {
                int w = Math.Max(1,width >> level), h = Math.Max(1,height >> level);
                Set("_Page", w, h, start, previous);
                if (level > 0)
                    Set("_Source", 0, 0, Math.Max(1,width >> (level-1)), Math.Max(1,height >> (level-1)));
                shader.Dispatch(level == 0 ? clear : reduce, (w+7)/8, (h+7)/8, 1);
                // Restore authored levels wherever their texel centers still
                // coincide. Farther out, the covered parent footprint wins.
                int border = padding >> level;
                if (border > 0 || padding == 0)
                {
                    int mask = (1 << level)-1;
                    Texture2D bound = null;
                    foreach (var tile in tiles)
                    {
                        var image = tile.Image;
                        int mip = tile.Level + level;
                        if (level > 0 && (tile.FixedFootprint || image == null || mip >= image.mipmapCount)) continue;
                        if (level > 0 && padding > 0 && (!Aligned(tile,mask) ||
                            (((image.width >> tile.Level) | (image.height >> tile.Level)) & mask) != 0)) continue;
                        var next = image ?? Texture2D.whiteTexture;
                        if (bound != next)
                        {
                            shader.SetTexture(copy, "_Input", next);
                            bound = next;
                        }
                        shader.SetInt("_HasSource", image == null ? 0 : 1);
                        shader.SetInt("_RefitColor", level == 0 && image != null &&
                            CanRefit(image,mip,destination) ? 1 : 0);
                        Set("_Options", mip, Wrap(next.wrapModeU), Wrap(next.wrapModeV), tile.FixedFootprint ? 2 : tile.Turn ? 1 : 0);
                        int guard = tile.FixedFootprint ? tile.FixedGuard : border;
                        Set("_Source", (tile.Source.x >> level)-guard, (tile.Source.y >> level)-guard,
                            Math.Max(1,next.width >> mip), Math.Max(1,next.height >> mip));
                        var rect = tile.Destination;
                        int dx = Math.Max(1,rect.width >> level)+2*guard, dy = Math.Max(1,rect.height >> level)+2*guard;
                        Set("_Tile", (rect.x >> level)-guard, (rect.y >> level)-guard, dx, dy);
                        shader.Dispatch(copy, (dx+7)/8, (dy+7)/8, 1);
                    }
                }
                previous = start;
                start += w*h;
            }

            var data = new uint[count];
            pixels.GetData(data);
            return data;
        }

        internal static TextureFormat PageFormat(TextureQualitySettings quality, BuildTarget target)
        {
            bool mobile = target == BuildTarget.Android || target == BuildTarget.iOS;
            if (quality.AtlasEncoding == AtlasCompression.None) return TextureFormat.RGBA32;
            return mobile ? quality.AtlasEncoding == AtlasCompression.High ? TextureFormat.ASTC_4x4 :
                quality.AtlasEncoding == AtlasCompression.Low ? TextureFormat.ASTC_8x8 : TextureFormat.ASTC_6x6 :
                quality.AtlasEncoding == AtlasCompression.High ? TextureFormat.BC7 : TextureFormat.DXT5;
        }

        internal static int BlockSize(TextureFormat format) => format switch
        {
            TextureFormat.BC7 or TextureFormat.DXT5 or TextureFormat.ASTC_4x4 => 4,
            TextureFormat.ASTC_6x6 => 6,
            TextureFormat.ASTC_8x8 => 8,
            _ => 0
        };

        // Restore matching compressed blocks verbatim. Only whole blocks
        // that read the same physical source texels can bypass re-encoding.
        // Rotated, wrapped and edge blocks keep the page encoder's output.
        internal static long RestoreBlocks(Texture2D page, IReadOnlyList<AtlasPixelLayout.Tile> tiles, int padding)
        {
            int block = BlockSize(page.format);
            if (block == 0 || !page.isReadable) return 0;
            int Blocks(int pixels) => (Math.Max(pixels,1)+block-1)/block;
            // Layouts group tiles by source. Keep at most one raw source
            // chain alive, even if a small page reads many large textures.
            Texture2D current = null;
            TextureMipChain input = null;
            byte[] output = null;
            long written = 0;
            foreach (var tile in tiles)
            {
                var image = tile.Image;
                if (tile.FixedFootprint || tile.Turn || image == null || image == page || image.format != page.format ||
                    image.graphicsFormat != page.graphicsFormat || image.isDataSRGB != page.isDataSRGB) continue;
                int offset = 0;
                for (int m = 0; m < page.mipmapCount && (padding >> m) > 0; m++)
                {
                    int mip = tile.Level+m, mask = (1 << m)-1;
                    if (mip >= image.mipmapCount || !Aligned(tile,mask) ||
                        (((image.width >> tile.Level) | (image.height >> tile.Level)) & mask) != 0) break;
                    int pitch = Blocks(page.width >> m)*16;
                    int start = offset;
                    offset += pitch*Blocks(page.height >> m);
                    int w = Math.Max(1,image.width >> mip), h = Math.Max(1,image.height >> mip);
                    int dx = (tile.Destination.x - tile.Source.x) >> m;
                    int dy = (tile.Destination.y - tile.Source.y) >> m;
                    if (dx % block != 0 || dy % block != 0) continue;
                    int guard = padding >> m;
                    int x0 = (Math.Max(0,(tile.Source.xMin >> m)-guard) + block-1)/block;
                    int y0 = (Math.Max(0,(tile.Source.yMin >> m)-guard) + block-1)/block;
                    int x1 = Math.Min(w,(tile.Source.xMax >> m)+guard)/block;
                    int y1 = Math.Min(h,(tile.Source.yMax >> m)+guard)/block;
                    if (x1 <= x0 || y1 <= y0) continue;
                    if (current != image)
                    {
                        try { input = TextureMipChain.Read(image); }
                        catch (Exception e) when (TextureSelection.Recoverable(e)) { input = null; }
                        current = image;
                    }
                    if (input == null) break;
                    var src = input.Level(mip);
                    output ??= page.GetRawTextureData();
                    if (offset > output.Length || src.Length != Blocks(w)*Blocks(h)*16) break;
                    int at = start + (y0+dy/block)*pitch + (x0+dx/block)*16;
                    int bytes = (x1-x0)*16;
                    for (int row=y0; row<y1; row++, at+=pitch)
                        src.Slice((row*Blocks(w)+x0)*16,bytes).CopyTo(output.AsSpan(at,bytes));
                    written += (long)bytes*(y1-y0);
                }
            }
            if (written != 0) page.LoadRawTextureData(output);
            return written;
        }

        internal static Texture2D Compose(AtlasPixelLayout.Tile[] tiles, int width, int height, int padding,
            TextureQualitySettings quality, BuildTarget target, AtlasPages.Sampling sampling)
        {
            TextureFormat format = PageFormat(quality,target);
            Texture2D dedicated = padding == 0 ? tiles[0].Image : null;
            if (dedicated != null && dedicated.isDataSRGB && dedicated.format == format &&
                dedicated.mipmapCount-tiles[0].Level == 1+Mathf.FloorToInt(Mathf.Log(Math.Max(width,height),2)))
            {
                var chain = TextureMipChain.Read(dedicated);
                if (chain != null)
                {
                    var copy = chain.CopyFrom(tiles[0].Level);
                    if (TextureMipChain.EnableStreaming(copy,dedicated.streamingMipmapsPriority))
                    {
                        copy.name = "TENOR Base Color Atlas";
                        return copy;
                    }
                    Object.DestroyImmediate(copy);
                }
            }
            var pixels = Raster(tiles,width,height,padding,format);
            if (pixels == null) return null;
            var image = format == TextureFormat.RGBA32
                ? new Texture2D(width, height, format, true, false)
                : TextureBlockEncoder.Encode(pixels,width,height,false,format,TextureCompressionQuality.Best,target);
            try
            {
                if (format == TextureFormat.RGBA32)
                {
                    image.GetRawTextureData<uint>().CopyFrom(pixels);
                    image.Apply(false, false);
                }
                image.name = "TENOR Base Color Atlas";
                image.wrapMode = TextureWrapMode.Clamp;
                if (dedicated != null)
                {
                    image.wrapModeU = dedicated.wrapModeU;
                    image.wrapModeV = dedicated.wrapModeV;
                }
                sampling.Apply(image);
                if (RestoreBlocks(image, tiles, padding) != 0) image.Apply(false,false);
                int priority = sampling.Priority;
                if (image.format != format || !TextureMipChain.EnableStreaming(image, priority))
                    throw new NotSupportedException("destination texture compression or streaming");
                return image;
            }
            catch { Object.DestroyImmediate(image); throw; }
        }
    }
}
