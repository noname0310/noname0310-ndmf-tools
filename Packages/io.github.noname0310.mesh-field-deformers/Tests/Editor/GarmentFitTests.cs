using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private Vector3[] FitPatch(ContactDeformation c, SMR r, float[] gap)
        {
            var g = new SurfaceGraph(r);
            var s = new ContactSurface(g, r, null, c, false, null);
            var delta = new Vector3[g.Count];
            _ = new GarmentArap(s, c, gap, Enumerable.Repeat(1f, g.Count).ToArray(), delta);
            return delta;
        }

        [Test]
        public void SharedBudgetChoosesTheHigherValueEdgeRegardlessOfRendererOrder()
        {
            var first = Clothing(0);
            var second = Clothing(.01f);
            var a = new SurfaceGraph(first);
            var b = new SurfaceGraph(second);
            var low = new AdaptiveSubdivision(a);
            var high = new AdaptiveSubdivision(b);
            low.SelectEdge(a, 0, 1, .05f, 1);
            high.SelectEdge(b, 0, 1, .05f, 2);
            int remaining = 1;
            var output = AdaptiveSubdivision.BuildAll(new[] { low, high }, new[] { first, second },
                                                      new HashSet<Vector3>[2], null, false, ref remaining);
            foreach (var mesh in output)
                if (mesh != null)
                    ownedMeshes.Add(mesh);
            Assert.IsNull(output[0]);
            Assert.NotNull(output[1]);
            Assert.AreEqual(0, remaining);
        }

        [Test]
        public void StrongCoarseEdgesReserveSpaceForMoreValuableChildren()
        {
            var r = Clothing(0);
            var g = new SurfaceGraph(r);
            var split = new AdaptiveSubdivision(g);
            split.SelectEdge(g, 0, 1, .05f, 5);
            split.SelectEdge(g, 1, 2, .05f, 1);
            split.SelectEdge(g, 2, 0, .05f, 1);
            int remaining = 3;
            var output = AdaptiveSubdivision.BuildAll(new[] { split }, new[] { r }, new HashSet<Vector3>[1], null,
                                                      true, ref remaining);
            ownedMeshes.Add(output[0]);
            Assert.AreEqual(4, output[0].vertexCount);
            Assert.AreEqual(2, remaining);
        }

        [Test]
        public void SoftnessIsVisibleWhenTheGarmentIsHidden()
        {
            var r = Clothing(0);
            var hidden = Clothing(.004f);
            hidden.enabled = false;
            var copy = Clothing(0);
            var c = Contact(r, hidden);
            c.Visualization = ContactPreview.Softness;
            c.BaseSoftness = .25f;
            var batch = new ContactBatch(c, root.transform, 0, null,
                                         new Dictionary<SMR, SMR> { { r, copy }, { hidden, hidden } },
                                         nadena.dev.ndmf.preview.ComputeContext.NullContext);
            try
            {
                batch.Run();
                Assert.IsTrue(batch.Outputs[0].Heatmap);
                Assert.IsTrue(copy.sharedMesh.colors.All(color => Mathf.Abs(color.r - .2875f) < .01f));
                Assert.AreEqual(0, r.sharedMesh.colors.Length);
            }
            finally
            {
                foreach (var o in batch.Outputs)
                    o.Restore();
            }
        }

        [Test]
        public void OuterFitDoesNotChangeAcrossInnerSubdivisionLevels()
        {
            Vector3[] Fit(int levels)
            {
                var r = Clothing(0);
                var cloth = Clothing(.006f);
                var c = Contact(r, cloth);
                c.CompressionMm = 1;
                c.EdgePressure = false;
                c.PullOuterMeshIn = true;
                c.AdaptiveTessellation = true;
                c.SubdivisionLevels = levels;
                c.FitStrength = 1;
                c.Tension = 0;
                c.AdditionalTriangles = 64;
                var batch = Solve(c);
                Assert.IsTrue(batch.TrianglesAdded > 0);
                return cloth.sharedMesh.vertices;
            }
            var once = Fit(1);
            var deep = Fit(3);
            for (int i = 0; i < once.Length; i++)
                AssertVector(once[i], deep[i]);
        }

        [Test]
        public void ParallelPatchTranslatesAndTensionShortensItsPreferredMetric()
        {
            var outer = Renderer("Patch", new[] { Vector3.zero, Vector3.right * .01f, Vector3.up * .01f });
            var c = Contact(Body(), outer);
            c.EdgePressure = false;
            c.Tension = 0;
            c.FitStrength = 1;
            var gaps = Enumerable.Repeat(.006f, 3).ToArray();
            var delta = FitPatch(c, outer, gaps);
            foreach (var d in delta)
                AssertVector(Vector3.back * .0055f, d);
            c.Tension = 1;
            delta = FitPatch(c, outer, gaps);
            Assert.Less((Vector3.right * .01f + delta[1] - delta[0]).magnitude, .01f);
            c.MaximumPullMm = 0;
            Assert.That(FitPatch(c, outer, gaps).All(d => d.Equals(Vector3.zero)));
        }

        [Test]
        public void TensionStraightensASlackSpanWithoutMovingPinnedEnds()
        {
            var r = Renderer("Span", new[] { new Vector3(-.012f, 0, .005f), new Vector3(0, 0, .009f),
                                             new Vector3(.012f, 0, .005f), new Vector3(0, .005f, .009f) });
            r.sharedMesh.triangles = new[] { 0, 1, 3, 1, 2, 3 };
            var c = Contact(Body(), r);
            c.EdgePressure = false;
            c.DetailScaleMm = 0;
            c.FitStrength = .25f;
            var g = new SurfaceGraph(r);
            var s = new ContactSurface(g, r, null, c, false, null);
            s.Pin[0] = s.Pin[2] = 1;
            Vector3[] At(float t)
            {
                c.Tension = t;
                var d = new Vector3[4];
                _ = new GarmentArap(s, c, g.P.Select(p => p.z).ToArray(), new[] { 1f, 1f, 1f, 1f }, d);
                AssertVector(Vector3.zero, d[0]);
                AssertVector(Vector3.zero, d[2]);
                Assert.LessOrEqual(d[1].magnitude, .002251f);
                return d;
            }
            var rest = At(0);
            var middle = At(.5f);
            var taut = At(1);
            Assert.Less(taut[1].z, middle[1].z);
            Assert.Less(middle[1].z, rest[1].z);
        }

        [Test]
        public void TensionBridgesAConcavityAndDraftUsesTheSameSignedResponse()
        {
            var r = Renderer("Hollow", new[] { new Vector3(-.015f, 0, 0), Vector3.zero,
                                               new Vector3(.015f, 0, 0), Vector3.up * .005f });
            r.sharedMesh.triangles = new[] { 0, 1, 3, 1, 2, 3 };
            var c = Contact(Body(), r);
            c.EdgePressure = false;
            c.DetailScaleMm = 0;
            c.FitStrength = 1;
            var g = new SurfaceGraph(r);
            var s = new ContactSurface(g, r, null, c, false, null);
            var valid = new[] { 1f, 1f, 1f, 1f };
            var gap = new[] { .001f, .007f, .001f, .007f };
            var rest = new Vector3[4];
            c.Tension = 0;
            var draft = new GarmentArap(s, c, gap, valid, rest, draft: true);
            c.Tension = 1;
            var taut = new Vector3[4];
            _ = new GarmentArap(s, c, gap, valid, taut);
            Assert.Greater(taut[1].z - rest[1].z, .001f);
            Assert.Less(draft.TautPull(1), -.001f);
            Assert.LessOrEqual(taut[1].z, 0);
            Assert.GreaterOrEqual(taut[0].z, -.000501f);
        }

        [Test]
        public void SupportOnBothSidesPreservesAFreeSpan()
        {
            var outer = Renderer(
                "Bridge", new[] { Vector3.left * .016f, Vector3.zero, Vector3.right * .016f, Vector3.up * .005f });
            outer.sharedMesh.triangles = new[] { 0, 1, 3, 1, 2, 3 };
            var c = Contact(Body(), outer);
            c.EdgePressure = false;
            c.FitStrength = 1;
            c.Tension = 0;
            var d = FitPatch(c, outer, new[] { .001f, .008f, .001f, .001f });
            Assert.That(d[1].z, Is.EqualTo(-.0005f).Within(.00005f));
            Assert.Less((d[1] - d[0]).magnitude, .0001f);
        }

        [Test]
        public void DetailEnvelopePreservesRaisedTrimAcrossDisconnectedIslands()
        {
            var lower = new[] { Vector3.zero, Vector3.right * .006f, Vector3.up * .006f };
            var outer = Renderer("Trim", lower.Concat(lower.Select(v => v + Vector3.forward * .005f)).ToArray());
            outer.sharedMesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            var c = Contact(Body(), outer);
            c.EdgePressure = false;
            c.FitStrength = 1;
            c.Tension = 0;
            var d = FitPatch(c, outer, new[] { .002f, .002f, .002f, .007f, .007f, .007f });
            for (int i = 0; i < 3; i++)
                Assert.Less((d[i] - d[i + 3]).magnitude, .0012f);
        }

        [Test]
        public void GuardChecksTheEntireBlendAndLeavesRemoteTrianglesAlone()
        {
            var outer = Renderer("Blend", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.forward,
                                                  Vector3.forward + Vector3.right, Vector3.forward + Vector3.up });
            outer.sharedMesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            var g = new SurfaceGraph(outer);
            var d =
                new[] { Vector3.zero, -2 * Vector3.right, -2 * Vector3.up, Vector3.left, Vector3.left, Vector3.left };
            var scale = SurfaceOrientation.Limit(g, d);
            Assert.NotNull(scale);
            for (int i = 0; i <= 20; i++)
            {
                float t = i * .05f;
                Assert.Greater(Vector3.Cross(Vector3.right + t * d[1], Vector3.up + t * d[2]).z, .149f);
            }
            AssertVector(Vector3.left, d[4]);
        }

        [Test]
        public void AuthoredBoneSelectionsFollowShadowBones()
        {
            var body = Clothing(0);
            var proxy = Clothing(0);
            proxy.bones[0].SetParent(proxy.transform, false);
            proxy.transform.SetParent(null, true);
            try
            {
                var c = Contact(body, Clothing(.01f));
                c.BaseSoftness = .25f;
                c.SoftBones.Add(new BoneInfluence { Bone = body.bones[0] });
                var g = new SurfaceGraph(proxy);
                var surface = new ContactSurface(g, body, new ContactRig(root.transform, c), c, true, null);
                Assert.IsTrue(surface.Softness.All(s => s == 1));
                var influence = ContactRig.Influence(g, c.SoftBones, c.RigidBones, body);
                Assert.IsTrue(influence.All(x => x == 1));
            }
            finally
            {
                proxy.transform.SetParent(root.transform, true);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InnerLiftUsesFaceInteriorsAndRespectsCloserGarments(bool anotherLayer)
        {
            var body = Clothing(0);
            var outer = Body();
            outer.sharedMesh.vertices = outer.sharedMesh.vertices.Select(v => v + .005f * Vector3.forward).ToArray();
            var c = Contact(body, outer);
            c.BaseSoftness = 1;
            c.InnerOffsetMm = 2;
            c.MaximumBulgeMm = 0;
            if (anotherLayer)
                c.OuterMeshes.Add(Clothing(.001f));
            Solve(c);
            foreach (var v in body.sharedMesh.vertices)
                Assert.AreEqual(anotherLayer ? .5f : 2, v.z * 1000, .005f);
        }

        [TestCase(-2f, 6f, 9f, -2f, -1.5f)]
        [TestCase(-2f, .5f, 9f, -2f, -1.5f)]
        [TestCase(-2f, 6f, 1f, 0f, 5f)]
        [TestCase(-2f, 6f, 6f, -.5f, 0f)]
        [TestCase(0f, 6f, 9f, 0f, .5f)]
        [TestCase(2f, 6f, 9f, 2f, 2.5f)]
        [TestCase(2f, 1f, 9f, .5f, 1f)]
        [TestCase(2f, 6f, 0f, 2f, 6f)]
        [TestCase(2f, 25f, 9f, 0f, 25f)]
        public void ContactBandRespectsAvailableTravel(float offset, float initial, float pull, float inside,
                                                       float outside)
        {
            var body = Clothing(0);
            var cloth = Clothing(initial * .001f);
            var c = Contact(body, cloth);
            c.PullOuterMeshIn = true;
            c.MaximumPullMm = pull;
            c.InnerOffsetMm = offset;
            c.ClearanceMm = .5f;
            c.BaseSoftness = 1;
            c.FitStrength = 1;
            c.Tension = 0;
            c.EdgePressure = false;
            c.VolumeRecovery = .7f;
            Solve(c);
            for (int i = 0; i < 3; i++)
            {
                float inner = body.sharedMesh.vertices[i].z * 1000;
                float outer = cloth.sharedMesh.vertices[i].z * 1000;
                Assert.AreEqual(inside, inner, .005f);
                Assert.AreEqual(outside, outer, .005f);
                Assert.GreaterOrEqual(outer - inner, .495f);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LocalShadingStopsAtTheFirstRingAndPreservesSeparateIslands(bool animated)
        {
            var r = Renderer("Local", new[] { Vector3.zero, Vector3.right, Vector3.up, new Vector3(1, 1, 0),
                                              Vector3.right, Vector3.right * 2, new Vector3(2, 1, 0), Vector3.right,
                                              Vector3.up, new Vector3(1, 1, 1) });
            var mesh = r.sharedMesh;
            // 3 shares an unchanged face with 1 and 2. 4 shares just a position.
            // 7 and 8 are the matching side of a hard, independently shaded edge.
            mesh.triangles = new[] { 0, 1, 2, 1, 3, 2, 4, 5, 6, 7, 9, 8 };
            var n = mesh.normals;
            n[3] = new Vector3(.6f, 0, .8f);
            n[7] = n[8] = n[9] = Vector3.left;
            mesh.normals = n;
            mesh.tangents = Enumerable.Repeat(new Vector4(0, 1, 0, -1), 10).ToArray();
            var v = new Vector3[10];
            v[0] = Vector3.forward * .3f;
            var output = new SurfaceOutput(r, r);
            Assert.IsTrue(output.Write(v, animated ? "Fold" : null));
            var result = output.Result;
            ownedMeshes.Add(result);
            var dn = new Vector3[10];
            var dt = new Vector3[10];
            if (animated)
                result.GetBlendShapeFrameVertices(0, 0, new Vector3[10], dn, dt);
            else
            {
                dn = result.normals;
                dt = result.tangents.Select(t => (Vector3)t).ToArray();
            }
            Assert.Greater((dn[1] - (animated ? Vector3.zero : n[1])).sqrMagnitude, .001f);
            for (int i = 3; i < 10; i++)
            {
                Assert.AreEqual(animated ? Vector3.zero : n[i], dn[i]);
                Assert.AreEqual(animated ? Vector3.zero : Vector3.up, dt[i]);
                Assert.AreEqual(-1, result.tangents[i].w);
            }
        }

        [Test]
        public void FrameShadingDoesNotLeakAcrossRepeatedWritesOrUniformTranslations()
        {
            var r = Clothing(0);
            var o = new SurfaceOutput(r, r);
            Assert.IsTrue(o.Write(new[] { Vector3.forward, Vector3.zero, Vector3.zero }, "Tilt"));
            ownedMeshes.Add(o.Result);
            Assert.IsTrue(o.Write(Enumerable.Repeat(new Vector3(.1f, .2f, .3f), 3).ToArray(), "Move"));
            var dn = new Vector3[3];
            o.Result.GetBlendShapeFrameVertices(1, 0, new Vector3[3], dn, null);
            CollectionAssert.AreEqual(new Vector3[3], dn);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SmoothUvSplitSharesNormalsAndRetainsSeparateTangents(bool animated)
        {
            var r = Renderer("Seam", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.right,
                                             Vector3.one - Vector3.forward, Vector3.up });
            var m = r.sharedMesh;
            m.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            m.tangents = Enumerable.Range(0, 6).Select(i => new Vector4(i < 3 ? 1 : -1, 0, 0, 1)).ToArray();
            var output = new SurfaceOutput(r, r);
            var move = new Vector3[6];
            move[0] = Vector3.forward * .1f;
            Assert.IsTrue(output.Write(move, animated ? "Test" : null));
            var result = output.Result;
            ownedMeshes.Add(result);
            var normals = new Vector3[6];
            var tangents = new Vector3[6];
            if (animated)
                result.GetBlendShapeFrameVertices(0, 0, new Vector3[6], normals, tangents);
            else
            {
                normals = result.normals;
                tangents = result.tangents.Select(t => (Vector3)t).ToArray();
            }
            Assert.Greater(normals[1].sqrMagnitude, .0001f);
            AssertVector(normals[1], normals[3]);
            AssertVector(normals[2], normals[5]);
            AssertVector(tangents[1], -tangents[3]);
        }

        [TestCase(0f, 0)]
        [TestCase(.12f, 3)]
        [TestCase(1f, 63)]
        public void ShallowPressureSpendsFewerLevelsOnRigidAreas(float softness, int added)
        {
            var body = Clothing(0);
            var c = Contact(body, Clothing(.0005f));
            c.UseHumanoidJointProtection = false;
            c.TreatPhysBonesAsSoft = false;
            c.EdgePressure = false;
            c.BaseSoftness = softness;
            c.CompressionMm = 1.5f;
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.Tension = 0;
            c.AdaptiveTessellation = true;
            c.SubdivisionLevels = 3;
            Assert.AreEqual(added, Solve(c).TrianglesAdded);
        }

        [Test]
        public void RefinementFollowsTheRimAndRespectsTheSharedBudget()
        {
            var points = new List<Vector3>();
            var indices = new List<int>();
            for (int i = 0; i <= 10; i++)
            {
                points.Add(new Vector3(i * .02f, 0, 0));
                points.Add(new Vector3(i * .02f, .02f, 0));
                if (i == 0)
                    continue;
                int z = (i - 1) * 2;
                indices.AddRange(new[] { z, z + 2, z + 1, z + 1, z + 2, z + 3 });
            }
            var body = Renderer("Strip", points.ToArray());
            body.sharedMesh.triangles = indices.ToArray();
            var target = Clothing(0);
            var c = Contact(body, target);
            c.SubdivisionLevels = 3;
            c.RefinementWidthMm = 35;
            c.BaseSoftness = 1;
            var graph = new SurfaceGraph(body);
            var s = new ContactSurface(graph, body, new ContactRig(root.transform, c), c, true, null);
            var fit = new GarmentFit(new ContactSurface(new SurfaceGraph(target), target, null, c, false, null),
                                     new[] { s }, c, 0);
            var contact = SurfaceContact.Find(s, fit, c, true);
            contact.Depth.Clear();
            for (int f = 0; f < 16; f++)
                contact.Depth[f] = .0015f;
            var split = new AdaptiveSubdivision(graph);
            split.SelectContact(s, new[] { contact }, c, 2);
            int budget = 2;
            var mesh = split.Build(ref budget);
            Assert.NotNull(mesh);
            ownedMeshes.Add(mesh);
            Assert.AreEqual(0, budget);
            Assert.AreEqual(22, mesh.triangles.Length / 3);
            Assert.IsTrue(mesh.vertices.Skip(points.Count).All(v => v.x >= .13f));
        }
    }
}
