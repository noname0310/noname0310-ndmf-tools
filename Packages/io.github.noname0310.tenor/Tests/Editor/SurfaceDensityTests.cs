using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed class SurfaceDensityTests
    {
        private GameObject node;
        private Mesh mesh;
        private MeshRenderer renderer;
        private readonly List<int> indices = new();
        private readonly double[] histogram = new double[192];

        [SetUp]
        public void SetUp()
        {
            node = new GameObject("UV test");
            renderer = node.AddComponent<MeshRenderer>();
            mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                uv = new[] { Vector2.zero, Vector2.right, Vector2.up },
                triangles = new[] { 0, 1, 2 }
            };
            node.AddComponent<MeshFilter>().sharedMesh = mesh;
        }

        [Test]
        public void MissingGeometryProvidesNoDensityDiscount()
        {
            Object.DestroyImmediate(node.GetComponent<MeshFilter>());
            Assert.That(SurfaceDensity.Geometry.Capture(renderer), Is.Null);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(node);
            Object.DestroyImmediate(mesh);
        }

        private float Measure(int slot = 0) =>
            SurfaceDensity.Geometry.Capture(renderer)?.Measure(slot, indices, histogram) ?? 0;

        [Test]
        public void StretchUsesTheMajorAxisOfMirroredUvsInWorldSpace()
        {
            node.transform.localPosition = Vector3.one * 1200;
            node.transform.localScale = new Vector3(4, .125f, 3);
            mesh.uv = new[] { Vector2.one, new Vector2(1, -.5f), new Vector2(2, 1) };
            float expected = 4 / 1.5f;
            Assert.That(Measure(), Is.InRange(expected, expected * 1.091f));
            Assert.That(Measure(3), Is.EqualTo(Measure()), "An extra material draws the last submesh");
            Assert.That(Measure(-1), Is.Zero);
            mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.one };
            node.transform.localScale = Vector3.one;
            // A shear has nonzero singular values even though the area ratio is one.
            Assert.That(Measure(), Is.InRange(1.618f, 1.766f));
        }

        [Test]
        public void SurfacePercentileIsWeightedByAreaAndRespectsBaseVertices()
        {
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up,
                Vector3.zero, Vector3.right * .1f, Vector3.up * .1f };
            mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.up,
                Vector2.zero, Vector2.right * .01f, Vector2.up * .01f };
            mesh.subMeshCount = 2;
            mesh.SetIndices(new[] { 0, 1, 2, 3, 4, 5 }, MeshTopology.Triangles, 0);
            mesh.SetIndices(new[] { 0, 1, 2 }, MeshTopology.Triangles, 1, true, 3);
            Assert.That(Measure(0), Is.EqualTo(1f));
            Assert.That(Measure(1), Is.InRange(10f, 10.91f));
            Assert.That(Measure(0), Is.EqualTo(1f), "Each draw owns its distribution");
        }

        [Test]
        public void MissingDegenerateOrNonTriangleMappingsHaveNoDensity()
        {
            mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.right };
            Assert.That(Measure(), Is.Zero);
            mesh.uv = new[] { Vector2.zero, new Vector2(float.NaN, 1), Vector2.up };
            Assert.That(Measure(), Is.Zero);
            mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.up };
            mesh.SetIndices(new[] { 0, 1 }, MeshTopology.Lines, 0);
            Assert.That(Measure(), Is.Zero);
            mesh.uv = null;
            Assert.That(SurfaceDensity.Geometry.Capture(renderer), Is.Null);
        }

        [Test]
        public void ProjectionIsPerMipAndCannotDiscountSparseOrCutoutLoss()
        {
            var role = new SurfaceProfile(SurfaceRole.Mask, false);
            var fine = role.WithDensity(.0005f);
            var quality = TextureQuality.Balanced;
            Assert.That(role.Projection(quality), Is.EqualTo(1));
            Assert.That(fine.Projection(quality), Is.LessThan(fine.Projection(TextureQuality.High)));
            Assert.That(fine.Projection(quality, 1), Is.GreaterThan(fine.Projection(quality, 0)));
            Assert.That(fine.Projection(quality, 2), Is.EqualTo(1));
            var counts = new Vector4(2, 100, 0, 100);
            var sparse = new TextureError(counts, default, Vector4.one, default, default, default, default);
            var cutout = new TextureError(counts, Vector4.one, default, default, default, Vector4.one, Vector4.one);
            var dense = new TextureError(counts, Vector4.one, default, default, default, default, default);
            float Risk(TextureError e, int mip = 0) => fine.Risk(quality, TextureMeaning.Data, e, .5f, mip);
            Assert.That(Risk(sparse), Is.EqualTo(float.PositiveInfinity));
            Assert.That(Risk(cutout), Is.EqualTo(float.PositiveInfinity));
            Assert.That(Risk(dense), Is.LessThan(1));
            Assert.That(Risk(dense, 2), Is.GreaterThan(1));
        }
    }
}
