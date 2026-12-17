using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed class AtlasPixelTests
    {
        [Test]
        public void ConstantChartKeepsItsOriginalFootprintBesideReducedCharts()
        {
            var image = new Texture2D(256,256,TextureFormat.RGBA32,true);
            var material = new Material(Shader.Find("Unlit/Texture"))
            {
                mainTexture=image, mainTextureScale=new Vector2(-1,1), mainTextureOffset=new Vector2(.25f,-.125f)
            };
            var go = new GameObject("Shared image",typeof(MeshRenderer));
            try
            {
                var renderer = go.GetComponent<MeshRenderer>();
                var uv = new Vector2(32.75f,14.375f)/256;
                var input = new AtlasPixelLayout.Input(image,.25f);
                var patches = new[]
                {
                    new SurfaceCharts.Patch(new Rect(uv,Vector2.zero),new[] {0,1,2}),
                    new SurfaceCharts.Patch(new Rect(0,0,.25f,.25f),new[] {3,4,5})
                };
                Assert.That(input.Add(renderer,0,material,patches,4),Is.True);
                input.ShareOverlaps(128,4);
                var page = AtlasPixelLayout.Place(new AtlasPages.Page {Size=128,Padding=8},
                    new[] {input},TextureQuality.Balanced,BuildTarget.Android);
                var p = page.Map(renderer,0,1,uv)*128;
                Assert.That(p.x-Mathf.Floor(p.x),Is.EqualTo(.25f).Within(1e-5f));
                Assert.That(p.y-Mathf.Floor(p.y),Is.EqualTo(.375f).Within(1e-5f));
                var a = page.Map(renderer,0,3,Vector2.zero)*128;
                var b = page.Map(renderer,0,4,new Vector2(.25f,.25f))*128;
                Assert.That((a-b).sqrMagnitude,Is.EqualTo(2*16*16).Within(.001f));
                Assert.That(Vector2.Distance(p,a),Is.GreaterThan(8));
            }
            finally { Object.DestroyImmediate(go); Object.DestroyImmediate(material); Object.DestroyImmediate(image); }
        }

        [TestCase(4)]
        [TestCase(6)]
        [TestCase(8)]
        public void ConstantUvCellsOnlyUseFreeBlocksAndNeverDisplaceAnExistingChart(int block)
        {
            var image = new Texture2D(8,8);
            try
            {
                var occupied = new AtlasPixelLayout.Tile {Destination = new RectInt(8,8,30,30)};
                var tiles = new[] {occupied};
                var full = new AtlasPixelLayout.PointCells(tiles,48,48,8,block);
                Assert.That(full.Claim(image,Vector2Int.zero),Is.Null);
                Assert.That(full.AppendTo(tiles),Is.SameAs(tiles));
                var spare = new AtlasPixelLayout.PointCells(tiles,128,64,8,block);
                var a = spare.Claim(image,new Vector2Int(-1,2));
                Assert.That(a.FixedFootprint,Is.True);
                Assert.That(a.Level,Is.Zero);
                Assert.That((a.Destination.x+1)%block,Is.Zero);
                Assert.That((a.Destination.y+1)%block,Is.Zero);
                Assert.That(spare.Claim(image,new Vector2Int(-1,2)),Is.SameAs(a));
                Assert.That((a.Destination.x-a.FixedGuard)/block,Is.GreaterThan(45/block));
                Assert.That(a.Destination.y,Is.GreaterThanOrEqualTo(a.FixedGuard));
                Assert.That(a.Destination.xMax+a.FixedGuard,Is.LessThanOrEqualTo(128));
                Assert.That(spare.AppendTo(tiles),Is.EqualTo(new[] {occupied,a}));
            }
            finally { Object.DestroyImmediate(image); }
        }

        [TestCase(0f,0f,1f,1f)]
        [TestCase(.25f,.5f,0f,0f)]
        [TestCase(0f,.5f,1f,0f)]
        public void FullResolutionPointKeepsNativeFormatsAndIsolatesWhenReencoded(float w,float h,float sx,float sy)
        {
            var image = new Texture2D(64,64,TextureFormat.RGBA32,true);
            var material = new Material(Shader.Find("Unlit/Texture"))
            {
                mainTexture=image, mainTextureScale=new Vector2(sx,sy)
            };
            var go = new GameObject("Point",typeof(MeshRenderer));
            try
            {
                var input = new AtlasPixelLayout.Input(image,1);
                var patch = new SurfaceCharts.Patch(new Rect(.2f,.7f,w,h),new[] {0,1,2});
                Assert.That(input.Add(go.GetComponent<MeshRenderer>(),0,material,new[] {patch},1),Is.True);
                Assert.That(input.NeedsPointCells(image.format),Is.False);
                Assert.That(input.NeedsPointCells(TextureFormat.ASTC_8x8),Is.True);
            }
            finally { Object.DestroyImmediate(go); Object.DestroyImmediate(material); Object.DestroyImmediate(image); }
        }

        [Test]
        public void TinyChartWithDistinctCoordinatesStaysOnTheSharedMip()
        {
            var image = new Texture2D(64,64,TextureFormat.RGBA32,true);
            var material = new Material(Shader.Find("Unlit/Texture")) {mainTexture=image};
            var go = new GameObject("Small chart",typeof(MeshRenderer));
            try
            {
                var input = new AtlasPixelLayout.Input(image,.25f);
                var bounds = new Rect(.1f,.2f,1e-6f,1e-6f);
                var patch = new SurfaceCharts.Patch(bounds,new[] {0,1,2});
                Assert.That(input.Add(go.GetComponent<MeshRenderer>(),0,material,new[] {patch},1),Is.True);
                Assert.That(input.NeedsPointCells(TextureFormat.ASTC_6x6),Is.False);
                Assert.That(input.Tiles.Values.Single().Level,Is.EqualTo(2));
            }
            finally { Object.DestroyImmediate(go); Object.DestroyImmediate(material); Object.DestroyImmediate(image); }
        }

        [Test]
        public void ConstantUvUsesAnOffCenterGapWithoutAliasingTheNextFootprint()
        {
            var image = new Texture2D(8,8);
            try
            {
                // Only blocks 5 and 6 are free. A fixed two-block
                // stride would skip the only valid origin.
                var cells = new AtlasPixelLayout.PointCells(new[]
                {
                    new AtlasPixelLayout.Tile {Destination=new RectInt(8,8,24,8)},
                    new AtlasPixelLayout.Tile {Destination=new RectInt(64,8,8,8)}
                },80,24,8,8);
                var first = cells.Claim(image,Vector2Int.zero);
                Assert.That(first.Destination,Is.EqualTo(new RectInt(47,7,2,2)));
                Assert.That(cells.Claim(image,Vector2Int.one),Is.Null);
            }
            finally { Object.DestroyImmediate(image); }
        }

        [Test]
        public void ConstantUvCopiesAllFourWrappedTexelsAndExtendsOnlyTheseIntoTheGuard()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Compute shaders are required.");
            var image = new Texture2D(16,16,TextureFormat.RGBA32,true,false) {wrapMode=TextureWrapMode.Repeat};
            try
            {
                var data = new Color32[256];
                data[255] = new Color32(255,0,0,255);
                data[240] = new Color32(0,255,0,255);
                data[15] = new Color32(0,0,255,255);
                data[0] = new Color32(0,0,0,255);
                image.SetPixels32(data);
                image.Apply();
                var point = new AtlasPixelLayout.Tile
                {
                    Image=image, FixedGuard=4, Source=new RectInt(-1,-1,2,2), Destination=new RectInt(7,7,2,2)
                };
                var raster = AtlasPixelWriter.Raster(new[] {point},16,16,4,TextureFormat.ASTC_8x8);
                int errors = 0;
                for (int y=3; y<=12; y++)
                for (int x=3; x<=12; x++)
                {
                    uint expected = y<8 ? (x<8 ? 0xff0000ffu : 0xff00ff00u) : (x<8 ? 0xffff0000u : 0xff000000u);
                    if (raster[16*y+x] != expected) errors++;
                }
                Assert.That(errors,Is.Zero);
            }
            finally { Object.DestroyImmediate(image); }
        }

        [Test]
        public void ExtraPageWinsOverImplicitDownscale()
        {
            // Each chart needs just over half of a page on each axis.
            var items = Enumerable.Range(0,2).Select(i =>
                new AtlasPages.Unit(i,new[] { new Vector2Int(257,257) },0));
            var pages = AtlasPages.Select(items,128,512,2,TextureQuality.Compact,exactPixels:true);
            Assert.That(pages.Length, Is.EqualTo(2));
            Assert.That(pages.All(p => p.Size == 512 && p.FullDensity), Is.True);
            var forced = AtlasPages.Select(items,128,512,1,TextureQuality.Compact,exactPixels:true);
            Assert.That(forced.Single().FullDensity, Is.False);
        }

        [Test]
        public void EqualSizePagesPreferMatchingHardwareFilters()
        {
            var t = new Texture2D(4,4);
            try
            {
                var units = new AtlasPages.Unit[4];
                for (int i = 0; i < units.Length; i++)
                {
                    t.filterMode = (i&1) == 0 ? FilterMode.Point : FilterMode.Trilinear;
                    units[i] = new AtlasPages.Unit(i,new[] { new Vector2Int(48,112) },1,
                        sampler:new AtlasPages.Sampling(t));
                }
                var pages = AtlasPages.Select(units,128,128,2,TextureQuality.Balanced,exactPixels:true);
                Assert.That(pages.Length, Is.EqualTo(2));
                foreach (var page in pages)
                {
                    Assert.That(page.FullDensity,Is.True);
                    Assert.That(page.Units.Select(u => u.Id%2).Distinct().Count(),Is.EqualTo(1));
                }
            }
            finally { Object.DestroyImmediate(t); }
        }

        [TestCase(FilterMode.Point,FilterMode.Point)]
        [TestCase(FilterMode.Trilinear,FilterMode.Trilinear)]
        [TestCase(FilterMode.Point,FilterMode.Bilinear)]
        public void SharedPagesRetainCompatibleSamplerFields(FilterMode first, FilterMode second)
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Compute shaders are required.");
            var a = new Texture2D(32,32) { filterMode=first, mipMapBias=-.5f, anisoLevel=3 };
            var b = new Texture2D(32,32) { filterMode=second, mipMapBias=-.5f, anisoLevel=3 };
            var renderer = new GameObject("Shared UV test",typeof(MeshRenderer)).GetComponent<MeshRenderer>();
            var material = new Material(Shader.Find("Unlit/Texture"));
            Texture2D result = null;
            try
            {
                var samples = new[] { a,b };
                var inputs = new AtlasPixelLayout.Input[2];
                for (int i=0; i<2; i++)
                {
                    samples[i].SetPixels32(Enumerable.Repeat(new Color32(23,81,127,255),32*32).ToArray());
                    samples[i].Apply();
                    material.mainTexture = samples[i];
                    inputs[i] = new AtlasPixelLayout.Input(samples[i],1);
                    var patch = new SurfaceCharts.Patch(new Rect(0,0,1,1),new[] {0,1,2});
                    Assert.That(inputs[i].Add(renderer,i,material,new[] {patch},4),Is.True);
                }
                var page = AtlasPixelLayout.Place(new AtlasPages.Page { Size=128,Padding=4 },inputs,TextureQuality.Balanced);
                Assert.That(page.Details.Contains("Conflicting filter"),Is.EqualTo(first!=second));
                result = page.CreateImage(BuildTarget.StandaloneWindows64);
                Assert.That(result.streamingMipmaps,Is.True);
                if (first==second) Assert.That(result.filterMode,Is.EqualTo(first));
                Assert.That(result.anisoLevel,Is.EqualTo(a.anisoLevel));
                Assert.That(result.mipMapBias,Is.EqualTo(a.mipMapBias).Within(.001f));
            }
            finally
            {
                if (result != null) Object.DestroyImmediate(result);
                Object.DestroyImmediate(renderer.gameObject);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
            }
        }

        [Test]
        public void AThinIslandUsesARectangularPageAtItsOriginalDensity()
        {
            var input = new AtlasPages.Unit(0,new[] { new Vector2Int(990,88) },.8f);
            var page = AtlasPages.Select(new[] {input},128,1024,1,TextureQuality.Balanced,exactPixels:true).Single();
            Assert.That(page.FullDensity,Is.True);
            Assert.That(page.Extent,Is.EqualTo(new Vector2Int(1024,128)));
            Assert.That(page.Dedicated,Is.False);
        }

        [Test]
        public void FragmentedChartsKeepTheirPreferredMipOnADensePage()
        {
            // 2,500 rectangles of 20x20 with the eight-texel border.
            // The layout consumes 95% of a 1024 page but is an exact fit.
            var dims = Enumerable.Repeat(new Vector2Int(4,4),2500).ToArray();
            var page = AtlasPages.Select(new[] { new AtlasPages.Unit(0,dims,.7f) },
                128,1024,1,TextureQuality.Compact,exactPixels:true).Single();
            Assert.That(page.FullDensity,Is.True);
            var boxes = dims.Select(d => d + new Vector2Int(page.Padding*2,page.Padding*2)).ToArray();
            var rects = new RectInt[dims.Length];
            Assert.That(AtlasBins.Place(boxes,AtlasBins.Order(boxes),page.Size,page.Size,true,rects),Is.True);
            Assert.That(rects.All(r => r.width == 20 && r.height == 20 && r.x%20 == 0 && r.y%20 == 0 &&
                r.xMin >= 0 && r.xMax <= page.Size && r.yMin >= 0 && r.yMax <= page.Size),Is.True);
            Assert.That(rects.Distinct().Count(),Is.EqualTo(rects.Length));
        }

        [Test]
        public void SurvivingTrianglesDetermineUsageIncludingSeamsAndBaseVertices()
        {
            var mesh = new Mesh
            {
                vertices = new Vector3[8],
                uv = new[] { new Vector2(20,20), Vector2.zero, Vector2.right, Vector2.up, Vector2.right,
                    Vector2.one, Vector2.up, new Vector2(-100,-100) }
            };
            try
            {
                mesh.SetIndices(new[] {0,1,2,3,4,5},MeshTopology.Triangles,0,false,1);
                var charts = new SurfaceCharts(mesh);
                var patch = charts.Patches(0).Single();
                charts.Get(0, out var area);
                Assert.That(area,Is.EqualTo(1d));
                Assert.That(patch.Vertices, Is.EquivalentTo(Enumerable.Range(1,6)));
                Assert.That(patch.Bounds, Is.EqualTo(new Rect(0,0,1,1)));
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [Test]
        public void SurfaceCoverageUsesOnlyIndexedPositionsAndAccountsForReflections()
        {
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.one * 10000, Vector3.zero, Vector3.right, Vector3.up, Vector3.one * 900 },
                uv = new[] { Vector2.zero, Vector2.zero, Vector2.right, Vector2.up, Vector2.one }
            };
            try
            {
                mesh.SetIndices(new[] {0,1,2},MeshTopology.Triangles,0,false,1);
                var charts = new SurfaceCharts(mesh);
                charts.Patches(0);
                var matrix = Matrix4x4.TRS(Vector3.one * 1e7f,Quaternion.Euler(20,30,45),new Vector3(-2,3,17));
                Assert.That(charts.SurfaceArea(0,matrix),Is.EqualTo(3d).Within(1e-5));
                Assert.That(charts.SurfaceArea(0,Matrix4x4.identity),Is.EqualTo(.5d));
                Assert.That(charts.SurfaceArea(0,Matrix4x4.zero),Is.Zero);
                matrix.m00 = float.NaN;
                Assert.That(charts.SurfaceArea(0,matrix),Is.Zero);
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [Test]
        public void SurfaceShareOnlyRaisesStartingDetailAndDiscountsOversampledMips()
        {
            const int capacity = 4096;
            var large = new AtlasSurfaceDemand(.75,capacity,8192);
            var small = new AtlasSurfaceDemand(1d/64,capacity,8192);
            Assert.That(large.StartLevel(4096,3),Is.Zero);
            Assert.That(small.StartLevel(4096,3),Is.EqualTo(3));
            Assert.That(small.StartLevel(4096,1),Is.EqualTo(1));
            Assert.That(small.Importance(4096,1),Is.GreaterThan(0));
            Assert.That(small.Importance(4096,1),Is.LessThan(small.Importance(4096,3)));
            Assert.That(small.Importance(4096,3),Is.LessThan(large.Importance(4096,1)));
            Assert.That(default(AtlasSurfaceDemand).StartLevel(4096,2),Is.EqualTo(2));
            Assert.That(default(AtlasSurfaceDemand).Importance(4096,2),Is.EqualTo(4096d));
        }

        [Test]
        public void SparseAndMirroredTrianglesPayForOneRectangleButBothContributeToQuality()
        {
            var mesh = new Mesh
            {
                vertices = new Vector3[6],
                uv = new[] { Vector2.zero,Vector2.one,Vector2.up*.125f,
                    Vector2.up*.125f,Vector2.one,Vector2.zero },
                triangles = new[] { 0,1,2,3,4,5 }
            };
            try
            {
                var charts = new SurfaceCharts(mesh);
                Assert.That(charts.Get(0,out double area).Single(),Is.EqualTo(new Rect(0,0,1,1)));
                Assert.That(area,Is.EqualTo(.125d));
                charts.Get(0,out double cached);
                Assert.That(cached,Is.EqualTo(area));
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [TestCase(-1.25f,.75f,.13125f,-1.07f)]
        [TestCase(1,1,0,0)]
        [TestCase(-1,-1,.25f,2)]
        public void TransformsPreserveSubTexelPhaseAndDoNotQuantizeCorners(float sx, float sy, float x, float y)
        {
            var texture = new Texture2D(128,64,TextureFormat.RGBA32,true);
            var material = new Material(Shader.Find("Unlit/Texture")) {mainTexture=texture,
                mainTextureScale=new Vector2(sx,sy),mainTextureOffset=new Vector2(x,y)};
            var renderer = new GameObject("UV test",typeof(MeshRenderer)).GetComponent<MeshRenderer>();
            var bounds = new Rect(.93f,-.125f,.18f,.123f);
            try
            {
                var input = new AtlasPixelLayout.Input(texture,.5f);
                var patches = new[] { new SurfaceCharts.Patch(bounds,new[] {1,7,9}) };
                Assert.That(input.Add(renderer,0,material,patches,4),Is.True);
                var page = new AtlasPages.Page {Size=128,Padding=4};
                var raster = AtlasPixelLayout.Place(page,new[] {input},TextureQuality.High);
                var tile = input.Tiles.Values.Single();
                Assert.That(tile.Level,Is.EqualTo(1));
                var uv = bounds.min + bounds.size*.5813f;
                var expected = Vector2.Scale(Vector2.Scale(uv,material.mainTextureScale)+material.mainTextureOffset,new Vector2(64,32));
                var delta = raster.Map(renderer,0,1,uv)*128-(Vector2)tile.Destination.position;
                if (tile.Turn) delta = new Vector2(delta.y,tile.Source.height-delta.x);
                var mapped = delta+(Vector2)tile.Source.position;
                Assert.That(Math.Abs(Math.IEEERemainder(expected.x-mapped.x,64)),Is.LessThan(1e-5));
                Assert.That(Math.Abs(Math.IEEERemainder(expected.y-mapped.y,32)),Is.LessThan(1e-5));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(renderer.gameObject);
            }
        }

        [Test]
        public void SharedAreaRetainsSubpixelPositionsAcrossNestedAndWrappedCharts()
        {
            var texture = new Texture2D(128,128,TextureFormat.RGBA32,true) {wrapMode=TextureWrapMode.Repeat};
            var material = new Material(Shader.Find("Unlit/Texture")) { mainTexture=texture };
            var go = new GameObject("Slots", typeof(MeshRenderer));
            var renderer = go.GetComponent<MeshRenderer>();
            try
            {
                var input = new AtlasPixelLayout.Input(texture,1);
                var boxes = new[]
                {
                    new Rect(4,8,20,16), new Rect(5,9,8,8), new Rect(20,8,20,16),
                    new Rect(23,8,19,16), new Rect(132,-120,20,16)
                };
                for (int slot = 0; slot < boxes.Length; slot++)
                {
                    var box = boxes[slot];
                    var rect = new Rect(box.position/128,box.size/128);
                    var patch = new SurfaceCharts.Patch(rect,new[] {0,1,2});
                    Assert.That(input.Add(renderer,slot,material,new[]{patch},1),Is.True);
                }
                input.ShareOverlaps(128,4);
                var tile = input.Tiles.Values.Single();
                var page = new AtlasPages.Page { Size=128, Padding=4 };
                var atlas = AtlasPixelLayout.Place(page,new[]{input},TextureQuality.Balanced);
                for (int slot = 0; slot < boxes.Length; slot++)
                {
                    var pixel = boxes[slot].position + boxes[slot].size * .372f;
                    var local = atlas.Map(renderer,slot,1,pixel/128)*128 - (Vector2)tile.Destination.position;
                    if (tile.Turn) local = new Vector2(local.y,tile.Source.height-local.x);
                    var d = local+(Vector2)tile.Source.position-pixel;
                    Assert.That(Math.Abs(Math.IEEERemainder(d.x,128)),Is.LessThan(2e-5));
                    Assert.That(Math.Abs(Math.IEEERemainder(d.y,128)),Is.LessThan(2e-5));
                }
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        [TestCase(36,true)]
        [TestCase(112,false)]
        public void BlockAlignmentUsesOnlySpareRoomOnTheSamePage(int side, bool expected)
        {
            var tex = new Texture2D(128,128,TextureFormat.RGBA32,true,false);
            var material = new Material(Shader.Find("Unlit/Texture")) { mainTexture = tex };
            var owner = new GameObject("Alignment",typeof(MeshRenderer));
            try
            {
                tex.SetPixels32(new Color32[128*128]);
                tex.Apply();
                EditorUtility.CompressTexture(tex,TextureFormat.ASTC_6x6,TextureCompressionQuality.Normal);
                var input = new AtlasPixelLayout.Input(tex,1f);
                var renderer = owner.GetComponent<MeshRenderer>();
                var uv = new Rect(12f/128,4f/128,side/128f,side/128f);
                var surface = new SurfaceCharts.Patch(uv,new[] {0,1,2});
                Assert.That(input.Add(renderer,0,material,new[] {surface},4),Is.True);
                var raster = AtlasPixelLayout.Place(new AtlasPages.Page { Size=128,Padding=8 },
                    new[] {input},TextureQuality.Balanced,BuildTarget.Android);
                Assert.That(raster,Is.Not.Null);
                var tile = input.Tiles.Values.Single();
                var p = tile.Destination.position;
                var shift = p - tile.Source.position;
                Assert.That(!tile.Turn && shift.x%6 == 0 && shift.y%6 == 0, Is.EqualTo(expected));
                Assert.That(p.x, Is.InRange(8,128-8-side));
                Assert.That(p.y, Is.InRange(8,128-8-side));
                Assert.That(raster.Map(renderer,0,1,uv.center)*128,
                    Is.EqualTo((Vector2)p + Vector2.one*(side*.5f)));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(tex);
            }
        }

        [TestCase(TextureFormat.DXT5,4)]
        [TestCase(TextureFormat.BC7,4)]
        [TestCase(TextureFormat.ASTC_6x6,6)]
        public void AlignedNativeInteriorsBypassBlockReencoding(TextureFormat format,int block)
        {
            var src = new Texture2D(128,128,TextureFormat.RGBA32,true,false);
            var dst = new Texture2D(128,128,TextureFormat.RGBA32,true,false);
            try
            {
                var data = Enumerable.Range(0,128*128).Select(i =>
                    new Color32((byte)(i*31),(byte)(i>>2),(byte)i,255)).ToArray();
                src.SetPixels32(data);
                src.Apply();
                dst.SetPixels32(new Color32[128*128]);
                dst.Apply();
                EditorUtility.CompressTexture(src,format,TextureCompressionQuality.Normal);
                EditorUtility.CompressTexture(dst,format,TextureCompressionQuality.Normal);
                var tile = new AtlasPixelLayout.Tile
                {
                    Image=src, Level=1, Source=new RectInt(12,12,24,24), Destination=new RectInt(36,36,24,24)
                };
                var original = src.GetRawTextureData();
                var before = dst.GetRawTextureData();
                tile.Turn = true;
                Assert.That(AtlasPixelWriter.RestoreBlocks(dst,new[]{tile},4),Is.Zero);
                tile.Turn = false;
                tile.Destination = new RectInt(37,36,24,24);
                Assert.That(AtlasPixelWriter.RestoreBlocks(dst,new[]{tile},4),Is.Zero);
                tile.Destination = new RectInt(36,36,24,24);
                Assert.That(AtlasPixelWriter.RestoreBlocks(dst,new[]{tile},4),Is.GreaterThan(0));
                var raw = dst.GetRawTextureData();
                int Stride(int w) => (w+block-1)/block;
                int first = Stride(128)*Stride(128)*16;
                for (int j=0;j<24/block;j++)
                {
                    int a = first + ((12/block+j)*Stride(64)+12/block)*16;
                    int b = ((36/block+j)*Stride(128)+36/block)*16;
                    int n = 24/block*16;
                    Assert.That(original.AsSpan(a,n).SequenceEqual(raw.AsSpan(b,n)),Is.True);
                }
                Assert.That(raw.AsSpan(0,32).SequenceEqual(before.AsSpan(0,32)),Is.True);
                CollectionAssert.AreEqual(original,src.GetRawTextureData());
            }
            finally { Object.DestroyImmediate(src); Object.DestroyImmediate(dst); }
        }

        [Test]
        public void RegionMeasurementExcludesRemovedDetailAndIncludesEverySurvivingSlot()
        {
            using var metrics = TextureMetrics.Create();
            if (metrics == null) Assert.Ignore("Compute shaders are required.");
            var image = new Texture2D(128,64,TextureFormat.RGBA32,true,false)
                { wrapMode = TextureWrapMode.Clamp, anisoLevel = 1 };
            try
            {
                var original = Enumerable.Range(0,128*64).Select(i => (i%128) < 64 || i%2 == 0
                    ? new Color32(255,255,255,255) : new Color32(0,0,0,0)).ToArray();
                image.SetPixels32(original);
                image.Apply();
                var left = new Rect(.1f,.1f,.2f,.8f);
                var only = new TextureRegions(image);
                only.Add(left,Vector2.one,Vector2.zero);
                var both = new TextureRegions(image);
                both.Add(left,Vector2.one,Vector2.zero);
                both.Add(left,new Vector2(-1,1),Vector2.right);
                var first = metrics.Features(image,TextureMeaning.Color,regions:only);
                var joint = metrics.Features(image,TextureMeaning.Color,regions:both);
                Assert.That(first.Detail, Is.Zero.Within(1e-5f));
                Assert.That(joint.Detail, Is.GreaterThan(.1f));
                Assert.That(first.Opaque,Is.True);
                Assert.That(joint.Opaque,Is.False);
                TextureError Loss(TextureRegions regions) =>
                    metrics.Error(image,image,TextureMeaning.Color,0,1,AlphaThresholds.All,regions:regions);
                Assert.That(Loss(only).Rms,Is.Zero.Within(1e-6f));
                Assert.That(Loss(both).LosesCoverage(TextureQuality.Compact),Is.True);
                Assert.That(Loss(null).Rms,Is.GreaterThan(.1f));
                Assert.Throws<InvalidOperationException>(() => only.Add(left,Vector2.one,Vector2.zero));
            }
            finally { Object.DestroyImmediate(image); }
        }

        [Test]
        public void RemovingATriangleCanRemoveDetailEvenWhenTheUvBoundsAreUnchanged()
        {
            var image = new Texture2D(256,256,TextureFormat.RGBA32,true,false)
                { wrapMode=TextureWrapMode.Clamp, anisoLevel=1 };
            var mesh = new Mesh
            {
                vertices = new Vector3[4],
                uv = new[] { Vector2.zero,Vector2.right,Vector2.up,Vector2.one },
                subMeshCount = 2
            };
            try
            {
                mesh.SetTriangles(new[] { 0,1,2 },0);
                mesh.SetTriangles(new[] { 1,2,3 },1);
                var charts = new SurfaceCharts(mesh);
                var one = new TextureRegions(image);
                var both = new TextureRegions(image);
                for (int i=0; i<2; i++)
                {
                    Assert.That(charts.Get(i).Single(),Is.EqualTo(new Rect(0,0,1,1)));
                    charts.AddRegions(i,both,Vector2.one,Vector2.zero);
                }
                charts.AddRegions(0,one,Vector2.one,Vector2.zero);
                var part = one.At(0);
                Assert.That(part,Is.Not.Null);
                Assert.That(part.Pixels,Is.InRange(32768,43008));
                Assert.That(part.Groups.Contains((28u<<16)|28u),Is.False);
                Assert.That(both.At(0),Is.Null,"Both triangles together sample the full image.");
            }
            finally { Object.DestroyImmediate(mesh); Object.DestroyImmediate(image); }
        }

        [TestCase(TextureWrapMode.Clamp)]
        [TestCase(TextureWrapMode.Repeat)]
        [TestCase(TextureWrapMode.Mirror)]
        [TestCase(TextureWrapMode.MirrorOnce)]
        public void TriangleCoverageContainsTheWholeBilinearFootprint(TextureWrapMode wrap)
        {
            var image = new Texture2D(247,153,TextureFormat.RGBA32,true,false)
                { wrapMode=wrap, anisoLevel=1 };
            try
            {
                var random = new System.Random(589);
                float Next() => (float)random.NextDouble();
                for (int trial=0; trial<48; trial++)
                {
                    var uv = new[] { new Vector2(Next(),Next()),new Vector2(Next(),Next()),new Vector2(Next(),Next()) };
                    if (trial%4 == 0) uv[1].y = uv[0].y;
                    if (trial%7 == 0) uv[2] = uv[0];
                    var scale = new Vector2(trial%2 == 0 ? -1.4f : 1f,.8f);
                    var offset = new Vector2(Next(),Next()-.5f);
                    var mask = new TextureRegions(image);
                    mask.Add(uv,new[] {0,1,2},scale,offset);
                    for (int level=0; level<image.mipmapCount; level++)
                    {
                        var tiles = mask.At(level);
                        if (tiles == null) continue;
                        var selected = new System.Collections.Generic.HashSet<uint>(tiles.Groups);
                        int misses = 0;
                        for (int a=0; a<=10; a++)
                        for (int b=0; b<=10-a; b++)
                        {
                            var p = Vector2.Scale(scale,(uv[0]*a+uv[1]*b+uv[2]*(10-a-b))*.1f)+offset;
                            int x = Mathf.FloorToInt(p.x*tiles.Width-.5f), y = Mathf.FloorToInt(p.y*tiles.Height-.5f);
                            for (int i=0; i<4; i++)
                            {
                                int u = Address(x+(i&1),tiles.Width,wrap);
                                int v = Address(y+(i>>1),tiles.Height,wrap);
                                if (!selected.Contains((uint)((v/8<<16)|(u/8)))) misses++;
                            }
                        }
                        Assert.That(misses,Is.Zero,$"Missing footprint at trial {trial}, level {level}.");
                    }
                }
            }
            finally { Object.DestroyImmediate(image); }
        }

        [TestCase(TextureWrapMode.Clamp)]
        [TestCase(TextureWrapMode.Repeat)]
        [TestCase(TextureWrapMode.Mirror)]
        [TestCase(TextureWrapMode.MirrorOnce)]
        public void RegionsRetainBilinearNeighborsAcrossEverySurvivingMip(TextureWrapMode wrap)
        {
            var image = new Texture2D(93,47,TextureFormat.RGBA32,true,false) { wrapMode=wrap, anisoLevel=1 };
            try
            {
                var random = new System.Random(48);
                for (int i=0; i<80; i++)
                {
                    var uv = new Rect((float)random.NextDouble()*3-1,(float)random.NextDouble()*3-1,.09f,.16f);
                    var mask = new TextureRegions(image);
                    mask.Add(uv,Vector2.one,Vector2.zero);
                    for (int level=0; level<image.mipmapCount; level++)
                    {
                        int w=Math.Max(1,93>>level),h=Math.Max(1,47>>level);
                        var cells=mask.At(level);
                        if (cells==null) continue;
                        Assert.That(cells.Pixels,Is.EqualTo(cells.Groups.Sum(p =>
                            Math.Min(8,w-(int)(p&65535)*8)*Math.Min(8,h-(int)(p>>16)*8))));
                        int missing = 0;
                        for (int x=Mathf.FloorToInt(uv.xMin*w-.5f);x<=Mathf.CeilToInt(uv.xMax*w-.5f);x++)
                        for (int y=Mathf.FloorToInt(uv.yMin*h-.5f);y<=Mathf.CeilToInt(uv.yMax*h-.5f);y++)
                        {
                            int a=Address(x,w,wrap)/8, b=Address(y,h,wrap)/8;
                            if (!cells.Groups.Contains((uint)((b<<16)|a))) missing++;
                        }
                        Assert.That(missing,Is.Zero);
                    }
                }
            }
            finally { Object.DestroyImmediate(image); }
        }

        private static int Address(int x,int n,TextureWrapMode wrap)
        {
            if (wrap == TextureWrapMode.Clamp) return Math.Clamp(x,0,n-1);
            if (wrap == TextureWrapMode.Repeat) return (x%n+n)%n;
            if (x < 0) x = -1-x;
            if (wrap == TextureWrapMode.MirrorOnce) return Math.Min(x,n-1);
            return (x/n)%2 == 0 ? x%n : n-1-x%n;
        }

        [TestCase(TextureFormat.DXT1, 1, 17, 255, true)]
        [TestCase(TextureFormat.DXT1, 2, 17, 255, true)]
        [TestCase(TextureFormat.DXT5, 1, 17, 255, true)]
        [TestCase(TextureFormat.DXT5, 1, 17, 183, false)]
        [TestCase(TextureFormat.DXT1, 1, 26, 255, false)]
        [TestCase(TextureFormat.DXT1, 3, 17, 255, false)]
        public void OnlyNearbyOpaqueBlockColorsCanBeRefitOnAFormatChange(
            TextureFormat format, int level, int topRed, int alpha, bool refit)
        {
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.SupportsTextureFormat(format))
                Assert.Ignore("This device cannot sample the test blocks.");
            var image = new Texture2D(64,64,format,true,false) { filterMode = FilterMode.Bilinear };
            try
            {
                // Constant BC blocks. The selected mip and its tail have
                // a red endpoint of 16/31. Only the original image differs.
                int stride = format == TextureFormat.DXT1 ? 8 : 16;
                for (int m = 0; m < image.mipmapCount; m++)
                {
                    int blocks = Math.Max(1,16 >> m);
                    var raw = new byte[blocks*blocks*stride];
                    for (int k = 0; k < raw.Length; k += stride)
                    {
                        if (stride == 16) raw[k] = raw[k+1] = (byte)(m == 0 ? alpha : 255);
                        raw[k+stride-7] = (byte)((m == 0 ? topRed : 16) << 3);
                    }
                    image.SetPixelData(raw,m);
                }
                image.Apply(false,false);
                int side = 64 >> level;
                var tile = new AtlasPixelLayout.Tile
                {
                    Image = image, Level = level, Source = new RectInt(0,0,side,side),
                    Destination = new RectInt(8,8,side,side), Turn = true
                };
                uint[] Draw(TextureFormat output) =>
                    AtlasPixelWriter.Raster(new[]{tile},64,64,4,output);
                var native = Draw(format);
                var encoded = Draw(TextureFormat.ASTC_6x6);
                const int p = 8*64+8;
                Assert.That(native[p] & 255,Is.EqualTo(132).Within(1));
                if (refit && QualitySettings.activeColorSpace == ColorSpace.Linear)
                {
                    Assert.That(encoded[p] & 255,Is.InRange(134,139));
                    Assert.That(encoded[p] & ~255u,Is.EqualTo(native[p] & ~255u));
                    Assert.That(encoded[p-1],Is.EqualTo(encoded[p]),"The gutter must use the same refit.");
                }
                else Assert.That(encoded[p],Is.EqualTo(native[p]));
                Assert.That(encoded[64*64+4*32+4],Is.EqualTo(native[64*64+4*32+4]));
                tile.Level = 0;
                Assert.That(Draw(TextureFormat.ASTC_6x6)[p],Is.EqualTo(Draw(format)[p]));
            }
            finally { Object.DestroyImmediate(image); }
        }

        [TestCase(TextureWrapMode.Clamp,false)]
        [TestCase(TextureWrapMode.Repeat,true)]
        [TestCase(TextureWrapMode.Mirror,true)]
        [TestCase(TextureWrapMode.MirrorOnce,false)]
        [TestCase(TextureWrapMode.Clamp,true)]
        [TestCase(TextureWrapMode.Repeat,false)]
        [TestCase(TextureWrapMode.Mirror,false)]
        [TestCase(TextureWrapMode.MirrorOnce,true)]
        public void EveryTexelAndGuardMatchesTheSelectedAuthoredLevel(TextureWrapMode wrap, bool rotate)
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Compute shaders are required.");
            var image = new Texture2D(128,64,TextureFormat.RGBA32,true,false){wrapMode=wrap};
            Texture2D page = null;
            try
            {
                for (int level = 0; level < image.mipmapCount; level++)
                {
                    int w = Math.Max(1, image.width>>level), h = Math.Max(1, image.height>>level);
                    var pixels = new Color32[w*h];
                    for (int i=0;i<pixels.Length;i++)
                        pixels[i] = new Color32((byte)i,(byte)(i/w*5),(byte)(level*27),(byte)(i*11));
                    image.SetPixels32(pixels,level);
                }
                image.Apply(false,false);
                var target = new AtlasPixelLayout.Tile
                {
                    Image = image, Level = 1, Source = new RectInt(-12,24,36,16),
                    Destination = new RectInt(16,8,rotate?16:36,rotate?36:16), Turn=rotate
                };
                var raster = AtlasPixelWriter.Raster(new[]{target},128,64,4,TextureFormat.ASTC_6x6);
                Assert.That(raster,Is.Not.Null);
                page = new Texture2D(128,64,TextureFormat.RGBA32,true,false);
                page.GetRawTextureData<uint>().CopyFrom(raster);
                page.Apply(false,false);
                for (int level=0;level<=2;level++)
                {
                    int d=4>>level,w=64>>level,h=32>>level;
                    var src = image.GetPixels32(level+1);
                    var dst = page.GetPixels32(level);
                    int wrong=0;
                    for (int y=-d;y<(16>>level)+d;y++)
                    for (int x=-d;x<(36>>level)+d;x++)
                    {
                        int i = Address((-12>>level)+x,w,wrap), j = Address((24>>level)+y,h,wrap);
                        int u = (16>>level)+(rotate ? (16>>level)-y-1 : x);
                        int v = (8>>level)+(rotate ? x : y);
                        if (!src[j*w+i].Equals(dst[v*(128>>level)+u])) wrong++;
                    }
                    Assert.That(wrong, Is.Zero, "copy, guard or rotation at level " + level);
                }
            }
            finally { Object.DestroyImmediate(image); if (page != null) Object.DestroyImmediate(page); }
        }
    }
}
