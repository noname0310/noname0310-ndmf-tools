using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed class AtlasLayoutTests
    {
        private static AtlasPages.Unit Unit(int index, int side) =>
            new(index, new[] { new Vector2Int(side, side) }, 1);

        [Test]
        public void RelatedTogglesPreferTheSamePageWithoutRequiringSeparatePages()
        {
            AtlasPages.Unit Garment(int id, int signal) => new(id, new[] {new Vector2Int(950, 1950)}, 1,
                new TextureActivity(new[] { signal }));
            var input = new[] { Garment(0, 2), Garment(1, 1), Garment(2, 2), Garment(3, 1) };
            var split = AtlasPages.Select(input, 128, 2048, 2, TextureQuality.High);
            Assert.That(split.Length, Is.EqualTo(2));
            Assert.That(split.All(p => p.Units.Length == 2 &&
                p.Units.Select(u => u.Activity.First).Distinct().Count() == 1), Is.True);
            var forced = AtlasPages.Select(input, 128, 2048, 1, TextureQuality.Balanced);
            Assert.That(forced.Single().Units.Length, Is.EqualTo(4));
            var small = input.Select(t => new AtlasPages.Unit(t.Id,
                new[] {new Vector2Int(40, 40)}, 1, t.Activity));
            Assert.That(AtlasPages.Select(small,128,2048,2,TextureQuality.High).Length, Is.EqualTo(1));
        }

        [Test]
        public void SharedAndUnknownActivationHintsDoNotSplitCommonInputs()
        {
            var unknown = new TextureActivity(new[] {0, 1});
            var common = new TextureActivity(new[] {1, 2, 1});
            var a = new TextureActivity(new[] {1});
            var b = new TextureActivity(new[] {2});
            Assert.That(a.Distance(unknown), Is.Zero);
            Assert.That(a.Distance(common), Is.EqualTo(.5));
            Assert.That(a.Distance(b), Is.EqualTo(1));
            Assert.That(TextureActivity.Separation(new[] {a, common, unknown}, x => x, _ => 1), Is.Zero);
            Assert.That(TextureActivity.Separation(new[] {a, b, common}, x => x, _ => 1),
                Is.EqualTo(1d / 3).Within(1e-8));
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(4)]
        public void PageSizeAndCountUseTheExplicitLimitAcrossPresets(int limit)
        {
            var small = Enumerable.Range(0,4).Select(i => Unit(i, 44)).ToArray();
            var large = Enumerable.Range(0,4).Select(i => Unit(i, 1850)).ToArray();
            foreach (TextureQuality preset in Enum.GetValues(typeof(TextureQuality)))
            {
                Assert.That(AtlasPages.Select(small,128,2048,limit,preset).Single().Size, Is.EqualTo(128));
                var split = AtlasPages.Select(large,128,2048,limit,preset);
                Assert.That(split.Length, Is.EqualTo(limit));
                Assert.That(split.SelectMany(p => p.Units), Is.EquivalentTo(large));
                Assert.That(split.All(p => p.Size == 2048), Is.True);
            }
        }

        [Test]
        public void EmptyUvSpaceDoesNotConsumeTheOriginalTextureRectangle()
        {
            var mesh = new Mesh
            {
                vertices = new Vector3[6],
                uv = new[] { new Vector2(0,.25f), new Vector2(.05f,.25f), new Vector2(0,.3f),
                    new Vector2(.9f,.9f), new Vector2(.95f,.9f), new Vector2(.9f,.95f) },
                triangles = new[] { 0,1,2,3,4,5 }
            };
            try
            {
                var charts = new SurfaceCharts(mesh).Get(0);
                Assert.That(charts.Length, Is.EqualTo(2));
                foreach (var area in charts)
                {
                    Assert.That(area.width, Is.EqualTo(.05f).Within(1e-5f));
                    Assert.That(area.height, Is.EqualTo(.05f).Within(1e-5f));
                }
                var unit = new AtlasPages.Unit(0, charts.Select(r => new Vector2Int(
                    Mathf.CeilToInt(2048*r.width), Mathf.CeilToInt(2048*r.height))).ToArray(), 1);
                Assert.That(AtlasPages.Select(new[] { unit },128,4096,3,TextureQuality.High)[0].Size, Is.EqualTo(256));
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [Test]
        public void AllocationIsStableAndNeverDropsOrDuplicatesAnInput()
        {
            var random = new System.Random(173);
            foreach (int count in new[] { 1,2,4,6,9,10,24,78 })
            {
                var items = Enumerable.Range(0,count).Select(i => Unit(i, random.Next(8,1200))).ToArray();
                var a = AtlasPages.Select(items,128,2048,3,TextureQuality.Balanced);
                var b = AtlasPages.Select(items.Reverse(),128,2048,3,TextureQuality.Balanced);
                Assert.That(a.Length, Is.InRange(1,3));
                Assert.That(a.SelectMany(p => p.Units), Is.EquivalentTo(items));
                Assert.That(a.Select(p => p.Size), Is.EqualTo(b.Select(p => p.Size)));
                Assert.That(a.SelectMany(p => p.Units), Is.EqualTo(b.SelectMany(p => p.Units)));
                Assert.That(a.Sum(p => p.Score), Is.LessThanOrEqualTo(
                    AtlasPages.Select(items,128,2048,1,TextureQuality.Balanced)[0].Score));
            }
        }

        [Test]
        public void FragmentedImagesArePartitionedOptimallyWhenThereAreFewSources()
        {
            // Five sources and 185 UV islands. Compare with every two-page
            // partition without depending on the planner's iteration order.
            var sizes = new[] { 81, 74, 57, 45, 26 };
            var units = sizes.Select((edge, i) => new AtlasPages.Unit(i,
                Enumerable.Repeat(new Vector2Int(edge, edge), 37).ToArray(), .5f)).ToArray();
            const TextureQuality preset = TextureQuality.Balanced;
            double OnePage(IEnumerable<AtlasPages.Unit> group) =>
                AtlasPages.Select(group, 128, 1024, 1, preset).Sum(p => p.Score);
            double best = OnePage(units);
            for (int mask = 1; mask < (1 << (units.Length - 1)); mask++)
            {
                var first = units.Where(u => (mask & (1 << u.Id)) != 0).ToArray();
                best = Math.Min(best, OnePage(first) + OnePage(units.Except(first)));
            }
            var plan = AtlasPages.Select(units, 128, 1024, 2, preset);
            Assert.That(plan.SelectMany(p => p.Units), Is.EquivalentTo(units));
            Assert.That(plan.Sum(p => p.Score), Is.EqualTo(best).Within(1e-6));
        }

        [Test]
        public void FragmentedChartsKeepAPositiveTexelBudgetBeforeSavingSpace()
        {
            var charts = Enumerable.Repeat(Vector2Int.one, 4300).ToArray();
            var source = new AtlasPages.Unit(0, charts, 0);
            var page = AtlasPages.Select(new[] { source }, 128, 1024, 1, TextureQuality.Compact).Single();
            Assert.That(page.Size, Is.EqualTo(1024));
            Assert.That(page.Padding, Is.InRange(1, 7));
            int side = page.Padding * 2 + 1;
            Assert.That(side * side * charts.Length, Is.LessThanOrEqualTo(.70 * page.Size * page.Size));
            page = AtlasPages.Select(new[] { source }, 128, 2048, 1, TextureQuality.High).Single();
            Assert.That(page.Size, Is.EqualTo(2048));
            Assert.That(page.Padding, Is.EqualTo(8));
        }

        [Test]
        public void SparseTilesUseTheSpaceToTheRightOfATallerImage()
        {
            var sizes = new[] { new Vector2Int(320,448), new Vector2Int(128,128), new Vector2Int(128,128) };
            var placements = new RectInt[sizes.Length];
            Assert.That(AtlasBins.PackTiles(sizes, 1024, placements, out int width, out int height), Is.True);
            Assert.That(width, Is.EqualTo(512));
            Assert.That(height, Is.EqualTo(512));
            Assert.That(AtlasBins.PackTiles(sizes, 256, placements, out _, out _), Is.False);
        }

        [Test]
        public void SparsePackingRetainsMipAlignmentAndNeverRegressesTheRowLayout()
        {
            var random = new System.Random(3247);
            for (int n = 1; n <= 8; n++)
            for (int test = 0; test < 35; test++)
            {
                int alignment = 1 << random.Next(0,5);
                var sizes = Enumerable.Range(0,n).Select(_ =>
                    new Vector2Int(random.Next(1,25),random.Next(1,20)) * alignment).ToArray();
                var placements = new RectInt[n];
                Assert.That(AtlasBins.PackTiles(sizes, 4096, placements, out int width, out int height), Is.True);
                Assert.That(Mathf.IsPowerOfTwo(width) && Mathf.IsPowerOfTwo(height));
                for (int i = 0; i < n; i++)
                {
                    var r = placements[i];
                    Assert.That(r.size, Is.EqualTo(sizes[i]));
                    Assert.That(r.xMin >= 0 && r.yMin >= 0 && r.xMax <= width && r.yMax <= height);
                    Assert.That(r.x % alignment == 0 && r.y % alignment == 0);
                    for (int j = 0; j < i; j++)
                        if (r.Overlaps(placements[j])) Assert.Fail("Tile overlap.");
                }
                var order = sizes.OrderByDescending(r => r.y).ThenByDescending(r => r.x).ToArray();
                for (int w = Mathf.NextPowerOfTwo(sizes.Max(t => t.x)); w <= 4096; w *= 2)
                {
                    int x = 0, y = 0, end = 0;
                    foreach (var r in order)
                    {
                        if (x + r.x > w) { x = 0; y = end; }
                        x += r.x;
                        end = Math.Max(end, y + r.y);
                    }
                    Assert.That(width * height, Is.LessThanOrEqualTo(w * Mathf.NextPowerOfTwo(end)));
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PlacementEitherRejectsOrKeepsEveryRectangleInsideWithNoOverlap(bool rotate)
        {
            var random = new System.Random(352);
            for (int i = 0; i < 200; i++)
            {
                var extents = Enumerable.Range(0, random.Next(1,81)).Select(_ =>
                    new Vector2Int(random.Next(1,101),random.Next(1,110))).ToArray();
                var result = new RectInt[extents.Length];
                if (!AtlasBins.Place(extents,AtlasBins.Order(extents),384,512,rotate,result)) continue;
                for (int j = 0; j < result.Length; j++)
                {
                    var r = result[j];
                    Assert.That(r.xMin >= 0 && r.xMax <= 384 && r.yMin >= 0 && r.yMax <= 512);
                    Assert.That(r.size == extents[j] || rotate && r.size == new Vector2Int(extents[j].y,extents[j].x));
                    for (int k = 0; k < j; k++)
                        if (result[k].Overlaps(r)) Assert.Fail("Padded texture rectangles overlap.");
                }
            }
        }
    }
}
