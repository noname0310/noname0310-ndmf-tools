using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [TestCase(-.9f)]
        [TestCase(-2f)]
        public void CollapsedFacesLeaveTheContactFieldButKeepTheirTopology(float change)
        {
            var body = Renderer("Surface", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.down });
            var mesh = body.sharedMesh;
            mesh.triangles = new[] { 0, 1, 2, 0, 3, 1 };
            var delta = new Vector3[4];
            delta[2] = Vector3.up * change;
            mesh.AddBlendShapeFrame("A", 100, delta, null, null);
            var neutral = new SurfaceGraph(body, true);
            Assert.AreSame(neutral.Faces, neutral.ContactTriangles);
            body.SetBlendShapeWeight(0, 100);
            var posed = new SurfaceGraph(body, true);
            posed.Reuse(neutral.Field);
            CollectionAssert.AreEqual(new[] { 0, 3, 1 }, posed.ContactTriangles);
            CollectionAssert.AreEqual(neutral.Faces, mesh.triangles);
            CollectionAssert.AreEqual(neutral.Faces, posed.Faces);
            Assert.AreEqual(2, posed.Edges[SurfaceGraph.Key(0, 1)]);
            Assert.IsEmpty(posed.Neighbors[2]);
            Assert.AreEqual(0, posed.Area[2]);
            var p = new Vector3(.25f, -.5f, 0);
            Assert.IsTrue(posed.Field.Closest(p, .1f, out int face, out var bary, out _, out _));
            AssertVector(p, posed.Point(face, bary));
            Assert.AreEqual(.5f, posed.Interpolate(new[] { 0f, 0, 0, 1 }, face, bary), 1e-5f);
            Assert.AreEqual(6, new SurfaceGraph(body, false).ContactTriangles.Length);

            body.SetBlendShapeWeight(0, 10);
            var released = new SurfaceGraph(body, true);
            released.Reuse(posed.Field);
            Assert.AreSame(released.Faces, released.ContactTriangles);
            Assert.IsTrue(released.Field.Closest(new Vector3(.25f, .25f, 0), .1f, out _, out _, out _, out _));
        }

        [Test]
        public void RotatingSurfaceAndItsNormalsTogetherKeepsContact()
        {
            var body = Renderer("Surface", new[] { Vector3.zero, Vector3.right, Vector3.up });
            body.sharedMesh.AddBlendShapeFrame("A", 100, new[] { Vector3.zero, Vector3.zero, -2 * Vector3.up },
                                               Enumerable.Repeat(-2 * Vector3.forward, 3).ToArray(), null);
            body.SetBlendShapeWeight(0, 100);
            Assert.IsTrue(new SurfaceGraph(body, true).HasSurface);
            body.SetBlendShapeWeight(0, 50);
            Assert.IsFalse(new SurfaceGraph(body, true).HasSurface);
        }

        [Test]
        public void FilteredNeighborDoesNotLimitAnOtherwiseSafeDisplacement()
        {
            var body = Renderer("Surface", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.down });
            body.sharedMesh.triangles = new[] { 0, 1, 2, 0, 3, 1 };
            body.sharedMesh.AddBlendShapeFrame("A", 100,
                new[] { Vector3.zero, Vector3.zero, -.999f * Vector3.up, Vector3.zero }, null, null);
            body.SetBlendShapeWeight(0, 100);
            var d = new[] { .01f * Vector3.up, .01f * Vector3.up, Vector3.zero, Vector3.zero };
            Assert.IsNull(SurfaceOrientation.Limit(new SurfaceGraph(body, true), d));
            Assert.IsNotNull(SurfaceOrientation.Limit(new SurfaceGraph(body, false), d));
        }

        [Test]
        public void RepairProjectionKeepsMotionThatDoesNotReduceOrientedArea()
        {
            var mesh = Renderer("Strip", new[] { Vector3.zero, Vector3.right, Vector3.up });
            mesh.sharedMesh.triangles = new[] { 0, 1, 2 };
            var g = new SurfaceGraph(mesh);
            var axis = new[] { Vector3.up, Vector3.forward, Vector3.down };
            var u = new[] { 0f, .7f, 2f };
            SurfaceOrientation.ProjectRepair(g, axis, u);
            Assert.AreEqual(0, u[0]);
            Assert.AreEqual(.7f, u[1]);
            Assert.That(u[2], Is.InRange(.8f, .85f));
            var d = new[] { axis[0] * u[0], axis[1] * u[1], axis[2] * u[2] };
            Assert.IsNull(SurfaceOrientation.Limit(g, d));
        }

        [Test]
        public void SevereFoldoverStopsAtStationaryCornersEvenOnOneMesh()
        {
            var mesh = Renderer("Strip", new[] { Vector3.zero, Vector3.right, .000001f * Vector3.up,
                                                Vector3.down, Vector3.left });
            mesh.sharedMesh.triangles = new[] { 0, 1, 2, 0, 4, 3 };
            var g = new SurfaceGraph(mesh);
            var d = new[] { Vector3.zero, Vector3.zero, Vector3.down, Vector3.forward, Vector3.forward };
            var scale = SurfaceOrientation.Limit(g, d);
            Assert.That(scale[2], Is.LessThan(1e-6f));
            Assert.AreEqual(1, scale[3]);
            Assert.AreEqual(1, scale[4]);
            AssertVector(Vector3.forward, d[4]);
            Assert.That((g.P[2] + d[2]).y, Is.GreaterThan(0));
        }

        [Test]
        public void ContactBatchLeavesTheCollapsedLayerAtItsAuthoredPose()
        {
            var tri = new[] { Vector3.left + Vector3.down, Vector3.right + Vector3.down, Vector3.up };
            var body = Renderer("Surface", tri.Concat(tri).ToArray());
            var source = body.sharedMesh;
            source.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            source.AddBlendShapeFrame("A", 100,
                tri.Select(v => -.75f * v).Concat(Enumerable.Repeat(Vector3.zero, 3)).ToArray(), null, null);
            body.SetBlendShapeWeight(0, 100);
            var c = Contact(body, Clothing(-.001f));
            Solve(c);
            Assert.AreNotSame(source, body.sharedMesh);
            CollectionAssert.AreEqual(source.triangles, body.sharedMesh.triangles);
            var posed = Bake(body);
            for (int i = 0; i < 3; i++)
                AssertVector(tri[i] * .25f, posed[i]);
            Assert.Less(posed.Skip(3).Average(v => v.z), -.001f);
        }

        [Test]
        public void ContactComponentsWithDifferentFacePoliciesSolveSeparately()
        {
            var body = Body();
            var a = Contact(body, Clothing());
            var b = Contact(body, Clothing());
            Assert.IsTrue(a.IgnoreCollapsedInnerFaces);
            Assert.AreEqual(1, ContactGroup.Collect(new[] { a, b }).Count);
            b.IgnoreCollapsedInnerFaces = false;
            Assert.AreEqual(2, ContactGroup.Collect(new[] { a, b }).Count);
        }
    }
}
