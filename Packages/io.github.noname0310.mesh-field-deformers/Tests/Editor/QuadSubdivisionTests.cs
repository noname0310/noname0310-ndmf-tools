using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private SkinnedMeshRenderer QuadPatch(float width = 1)
        {
            var patch = Renderer("Panel",
                                 new[] { Vector3.zero, Vector3.right * width, new Vector3(width, 1, 0), Vector3.up });
            patch.sharedMesh.triangles = new[] { 0, 1, 2, 2, 3, 0 };
            return patch;
        }

        private Mesh Refine(SkinnedMeshRenderer r, float threshold, int budget)
        {
            var g = new SurfaceGraph(r);
            var split = new AdaptiveSubdivision(g);
            split.Select(g, Enumerable.Range(0, g.Faces.Length / 3), threshold);
            int left = budget;
            var result = split.Build(ref left);
            if (result != null)
                ownedMeshes.Add(result);
            int added = result == null ? 0 : (result.triangles.Length - g.Faces.Length) / 3;
            Assert.AreEqual(budget - left, added);
            Assert.LessOrEqual(added, budget);
            if (result != null)
            {
                var tris = result.triangles;
                var points = result.vertices;
                for (int i = 0; i < tris.Length; i += 3)
                    Assert.Greater(
                        Vector3.Cross(points[tris[i + 1]] - points[tris[i]], points[tris[i + 2]] - points[tris[i]]).z,
                        0);
            }
            return result;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void QuadCenterInterpolatesAllCornersRegardlessOfDiagonal(bool flipped)
        {
            var r = QuadPatch();
            var mesh = r.sharedMesh;
            if (flipped)
                mesh.triangles = new[] { 3, 0, 1, 1, 2, 3 };
            var positions = mesh.vertices;
            positions[1].x = 1.2f;
            mesh.vertices = positions;
            mesh.uv = new[] { Vector2.zero, new Vector2(1, .2f), Vector2.one, Vector2.up };
            var rig = new[] { r.bones[0], Clothing(0).bones[0], Clothing(0).bones[0], Clothing(0).bones[0] };
            r.bones = rig;
            mesh.bindposes = rig.Select(t => t.worldToLocalMatrix).ToArray();
            mesh.boneWeights =
                Enumerable.Range(0, 4).Select(i => new BoneWeight { boneIndex0 = i, weight0 = 1 }).ToArray();
            var dz = new[] { Vector3.zero, Vector3.forward, Vector3.zero, Vector3.zero };
            mesh.AddBlendShapeFrame("Adjust", 100, dz, dz, dz);
            var output = Refine(r, .1f, 6);
            Assert.AreEqual(9, output.vertexCount);
            int center =
                System.Array.FindIndex(output.vertices, v => (v - new Vector3(.55f, .5f, 0)).sqrMagnitude < 1e-10f);
            Assert.GreaterOrEqual(center, 4);
            AssertVector(new Vector3(.5f, .55f, 0), output.uv[center]);
            var weights = output.boneWeights[center];
            Assert.AreEqual(.25f, weights.weight3, .0001f);
            var dv = new Vector3[9];
            var dn = new Vector3[9];
            var dt = new Vector3[9];
            output.GetBlendShapeFrameVertices(0, 0, dv, dn, dt);
            AssertVector(Vector3.forward * .25f, dv[center]);
            AssertVector(dv[center], dn[center]);
            AssertVector(dv[center], dt[center]);
        }

        [TestCase(.001f)]
        [TestCase(1f)]
        public void ContactRotationIsIndependentOfFaceArea(float size)
        {
            var p = new[] { Vector3.zero, Vector3.right * size, Vector3.up * size };
            var mesh = Renderer("Small contact", p).sharedMesh;
            mesh.triangles = new[] { 0, 1, 2 };
            var normals = Enumerable.Repeat(Vector3.forward, 3).ToArray();
            var tangents = Enumerable.Repeat(new Vector4(1, 0, 0, 1), 3).ToArray();
            var dn = new Vector3[3];
            var dt = new Vector3[3];
            var move = new[] { Vector3.zero, Vector3.forward * (.35f * size), Vector3.zero };
            new ContactShading(mesh, p, normals).Rotate(p, move, normals, tangents, dn, dt, .65f);
            for (int i = 0; i < p.Length; i++)
            {
                var n = normals[i] + dn[i];
                AssertVector(new Vector3(-.35f, 0, 1).normalized, n);
                Assert.AreEqual(0, Vector3.Dot(n, (Vector3)tangents[i] + dt[i]), 1e-5f);
            }
        }

        [Test]
        public void ShadingUsesTheCurrentShapeAndPreservesTheAuthoredFrames()
        {
            var r = Renderer("Fit", new[] { Vector3.zero, Vector3.right, Vector3.up });
            var mesh = r.sharedMesh;
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.normals = Enumerable.Repeat(Vector3.forward, 3).ToArray();
            var shortEdge = new[] { Vector3.zero, Vector3.left * .5f, Vector3.zero };
            mesh.AddBlendShapeFrame("Fit", 50, new Vector3[3], null, null);
            mesh.AddBlendShapeFrame("Fit", 100, shortEdge, null, null);
            var o = new SurfaceOutput(r, r);
            r.SetBlendShapeWeight(0, 75);
            var change = new[] { Vector3.zero, Vector3.forward * .3f, Vector3.zero };
            Assert.IsTrue(o.Write(change, "Contact"));
            ownedMeshes.Add(o.Result);
            var dn = new Vector3[3];
            var dp = new Vector3[3];
            o.Result.GetBlendShapeFrameVertices(1, 0, dp, dn, null);
            AssertVector(new Vector3(-.3f, 0, .75f).normalized, dn[1] + Vector3.forward);
            o.Result.GetBlendShapeFrameVertices(0, 1, dp, null, null);
            CollectionAssert.AreEqual(shortEdge, dp);
            CollectionAssert.AreEqual(mesh.vertices, o.Result.vertices);
        }

        [Test]
        public void NewTangentFramesAreOrthogonalAndKeepColorStorage()
        {
            var r = QuadPatch();
            var mesh = r.sharedMesh;
            var normals = new[] { Vector3.forward, Vector3.right, Vector3.forward, Vector3.up };
            var tangents = new[] { new Vector4(1, 0, 0, -1), new Vector4(0, 1, 0, -1),
                                   new Vector4(1, 0, 0, -1), new Vector4(0, 0, 1, -1) };
            mesh.normals = normals;
            mesh.tangents = tangents;
            mesh.colors32 = Enumerable.Repeat(new Color32(21, 62, 180, 255), 4).ToArray();
            var result = Refine(r, .1f, 6);
            Assert.AreEqual(9, result.vertexCount);
            var n = result.normals;
            var t = result.tangents;
            CollectionAssert.AreEqual(normals, n.Take(4));
            CollectionAssert.AreEqual(tangents, t.Take(4));
            Assert.AreEqual(UnityEngine.Rendering.VertexAttributeFormat.UNorm8,
                            result.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Color));
            for (int i = 4; i < result.vertexCount; i++)
            {
                Assert.AreEqual(-1, t[i].w);
                Assert.AreEqual(1, n[i].magnitude, 1e-5f);
                Assert.AreEqual(1, ((Vector3)t[i]).magnitude, 1e-5f);
                Assert.AreEqual(0, Vector3.Dot(n[i], t[i]), 1e-5f);
            }
        }

        [Test]
        public void SmoothingUsesPhysicalDistanceAndNeverCrossesASecondSheet()
        {
            var p = new[] { Vector3.zero, Vector3.right, Vector3.one - Vector3.forward, Vector3.up,
                            Vector3.forward * .0001f, Vector3.right + Vector3.forward * .0001f,
                            Vector3.up + Vector3.forward * .0001f };
            var mesh = Renderer("Adjacent layers", p).sharedMesh;
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3, 4, 5, 6 };
            var normals = mesh.normals;
            var tangents = new Vector4[0];
            var move = new Vector3[p.Length];
            move[1] = .2f * Vector3.forward;
            move[3] = .2f * Vector3.forward;
            move[5] = .3f * Vector3.forward;
            Vector3[] Sample(float scale, float radius)
            {
                var metric = p.Select(v => scale * v).ToArray();
                var shading = new ContactShading(mesh, p, normals, metric);
                var dn = new Vector3[p.Length];
                shading.Rotate(p, move, normals, tangents, dn, new Vector3[0], radius);
                return dn;
            }
            var local = Sample(.01f, .001f);
            var soft = Sample(.01f, .01f);
            var scaled = Sample(.1f, .1f);
            Assert.Less(soft[1].magnitude, local[1].magnitude);
            for (int i = 0; i < p.Length; i++)
                AssertVector(soft[i], scaled[i]);
            for (int i = 4; i < p.Length; i++)
                AssertVector(local[i], soft[i]);
        }

        [Test]
        public void ReconstructStripWhenOnlyOneSideRequestedACut()
        {
            var panel = QuadPatch(3);
            var graph = new SurfaceGraph(panel);
            var pending = new AdaptiveSubdivision(graph);
            pending.SelectEdge(graph, 0, 1, 1, 1);
            int budget = 2;
            var output = pending.Build(ref budget);
            Assert.NotNull(output);
            ownedMeshes.Add(output);
            Assert.AreEqual(0, budget);
            Assert.AreEqual(2, pending.ChildQuads.Count);
            Assert.That(output.vertices.Skip(4).All(v => v.x == 1.5f && (v.y == 0 || v.y == 1)));
            Assert.AreEqual(6, output.vertexCount);
        }

        [Test]
        public void CompletingAQuadDoesNotBypassDeferredFaces()
        {
            var panel = QuadPatch(3);
            var graph = new SurfaceGraph(panel);
            var pending = new AdaptiveSubdivision(graph);
            pending.SelectEdge(graph, 0, 1, 1, 1);
            pending.Defer(new[] { false, false, false, true });
            int budget = 6;
            var output = pending.Build(ref budget);
            Assert.NotNull(output);
            ownedMeshes.Add(output);
            Assert.AreEqual(5, output.vertexCount);
            Assert.AreEqual(5, budget);
            Assert.AreEqual(new Vector3(1.5f, 0, 0), output.vertices[4]);
        }

        [Test]
        public void GradedRefinementFadesAlongTheSurfaceOnly()
        {
            var points = new List<Vector3>();
            var faces = new List<int>();
            for (int i = 0; i < 6; i++)
            {
                points.Add(new Vector3(i, 0));
                points.Add(new Vector3(i, 1));
                if (i == 0)
                    continue;
                int j = (i - 1) * 2;
                faces.AddRange(new[] { j, j + 2, j + 1, j + 1, j + 2, j + 3 });
            }
            points.AddRange(new[] { new Vector3(0, 0, .001f), new Vector3(1, 0, .001f), new Vector3(0, 1, .001f) });
            faces.AddRange(new[] { 12, 13, 14 });
            var panel = Renderer("Strip", points.ToArray());
            panel.sharedMesh.triangles = faces.ToArray();
            var graph = new SurfaceGraph(panel);
            var field = new float[points.Count];
            field[0] = 1;
            graph.Grade(field, 4);
            for (int i = 0; i < 6; i++)
                Assert.AreEqual(Mathf.Max(0, 1 - i * .25f), field[i * 2], 1e-5f);
            Assert.AreEqual(0, field[12]);
        }

        [Test]
        public void FixedTopologyPreviewDoesNotDriftOrWriteTheSolvedMesh()
        {
            var inner = Clothing(0);
            var outer = Clothing(.0005f);
            var c = Contact(inner, outer);
            c.CompressionMm = 2;
            c.BaseSoftness = 1;
            c.FitStrength = 1;
            c.PullOuterMeshIn = true;
            c.AdaptiveTessellation = true;
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                var body = batch.Outputs[0];
                var garment = batch.Outputs[1];
                var exact = body.Result.vertices;
                var first = new ContactDragPreview.Values(c) { Inner = -3 };
                ContactDragPreview.Show(c, first);
                Assert.AreNotSame(body.Draft, body.Result);
                CollectionAssert.AreEqual(body.Result.triangles, body.Draft.triangles);
                var bodyVertices = body.Draft.vertices;
                var shellVertices = garment.Draft.vertices;
                Assert.IsFalse(shellVertices.SequenceEqual(garment.Result.vertices));
                Assert.IsFalse(bodyVertices.SequenceEqual(exact));
                ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { Inner = 1, Gap = 1.5f });
                ContactDragPreview.Show(c, first);
                CollectionAssert.AreEqual(bodyVertices, body.Draft.vertices);
                CollectionAssert.AreEqual(shellVertices, garment.Draft.vertices);
                Assert.AreEqual(2, c.CompressionMm);
                ContactDragPreview.Release(c, true);
                Assert.NotNull(body.Draft);
                ContactDragPreview.Release(c, false);
                Assert.IsNull(body.Draft);
                Assert.IsNull(garment.Draft);
                CollectionAssert.AreEqual(exact, body.Result.vertices);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void InfeasibleClearanceReportsTheRealResidualWithoutOvershootingTravel()
        {
            var inner = Clothing(0);
            var c = Contact(inner, Clothing(.0005f));
            c.MaximumIndentMm = 2;
            c.ClearanceMm = 20;
            c.ContactSmoothing = 1;
            var batch = Solve(c);
            Assert.Greater(batch.MaxResidual, .017f);
            foreach (var vertex in inner.sharedMesh.vertices)
                Assert.AreEqual(-.002f, vertex.z, 1e-6f);
        }

        [Test]
        public void LongStripCutsTheOppositePairInsteadOfTheDiagonal()
        {
            var output = Refine(QuadPatch(4), 1.5f, 12);
            Assert.AreEqual(6, output.vertexCount);
            Assert.AreEqual(4, output.triangles.Length / 3);
            Assert.IsTrue(output.vertices.Skip(4).All(v => v.x == 2 && (v.y == 0 || v.y == 1)));
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(4)]
        [TestCase(6)]
        [TestCase(9)]
        [TestCase(11)]
        [TestCase(12)]
        public void QuadBoundaryUsesOneSharedMidpointWithoutCracks(int budget)
        {
            var panel = Renderer("Two panels", new[] { Vector3.zero, Vector3.right, new Vector3(1, 1), Vector3.up,
                                                       new Vector3(2, 0), new Vector3(2, 1) });
            panel.sharedMesh.triangles = new[] { 0, 1, 2, 1, 4, 5, 2, 3, 0, 5, 2, 1 };
            var output = Refine(panel, .01f, budget);
            int center = System.Array.FindIndex(output.vertices, v => v == new Vector3(1, .5f, 0));
            var t = output.triangles;
            int Incidence(int a, int b)
            {
                int n = 0;
                for (int i = 0; i < t.Length; i++)
                {
                    int x = t[i], y = t[i - i % 3 + (i + 1) % 3];
                    if (x == a && y == b || x == b && y == a)
                        n++;
                }
                return n;
            }
            if (center >= 0)
            {
                Assert.AreEqual(0, Incidence(1, 2));
                Assert.AreEqual(2, Incidence(1, center));
                Assert.AreEqual(2, Incidence(center, 2));
            }
            else
                Assert.AreEqual(2, Incidence(1, 2));
            if (budget == 12)
                Assert.AreEqual(15, output.vertexCount);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DoNotPairAcrossMaterialsOrAFold(bool materials)
        {
            var r = QuadPatch();
            var m = r.sharedMesh;
            if (materials)
            {
                m.subMeshCount = 2;
                m.SetTriangles(new[] { 0, 1, 2 }, 0);
                m.SetTriangles(new[] { 0, 2, 3 }, 1);
            }
            else
            {
                var v = m.vertices;
                v[3].z = 2;
                m.vertices = v;
            }
            var graph = new SurfaceGraph(r);
            var candidates = graph.Edges.ToDictionary(e => e.Key, e => 1f);
            Assert.IsEmpty(new QuadSubdivision(graph, candidates).ByFace);
        }
    }
}
