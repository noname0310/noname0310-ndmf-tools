using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private static ContactLayer Interleave(ContactDeformation c, float gap, params SMR[] renderers)
        {
            var layer = new ContactLayer { GapMm = gap };
            layer.Meshes.AddRange(renderers);
            c.AdditionalLayers.Add(layer);
            return layer;
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FoldedLiningRejectsSidewaysProjectionsButKeepsContact(bool refine)
        {
            // A 0.15 mm wide return sits below the main panel. Extending its
            // face normal reaches back across the panel to an unrelated hem.
            var lining = Renderer("Fold", new[] {
                new Vector3(-.002f, 0, 0), new Vector3(.002f, 0, 0),
                new Vector3(0, .01f, 0), new Vector3(0, -.00015f, -.001f)
            });
            lining.sharedMesh.triangles = new[] { 0, 1, 2, 1, 0, 3 };
            var hem = Renderer("Hem", new[] {
                new Vector3(-.0003f, .002f, .0005f), new Vector3(.0003f, .002f, .0005f),
                new Vector3(0, .003f, .0005f)
            });
            var c = Contact(Body(), hem);
            c.ClearanceMm = 0;
            Interleave(c, 0, lining);
            var rig = new ContactRig(root.transform, c);
            var layer = new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null);
            GarmentFit Fit(GarmentFit previous) =>
                new GarmentFit(new ContactSurface(new SurfaceGraph(hem), hem, rig, c, false, null),
                               new[] { layer }, c, 0, previous?.Field);
            var fit = Fit(null);
            var reference = new ContactProjection(layer, fit, c, refine);
            var clear = SurfaceContact.Find(layer, fit, c, refine, reference);
            Assert.IsEmpty(clear.Depth);
            Assert.IsFalse(clear.Planes.Any(p => p.Limit < 0));

            // Move the hem through the middle of the narrow return. Both
            // tessellation and solving must see it, including on BVH replay.
            hem.sharedMesh.vertices = new[] {
                new Vector3(-.0003f, -.0001f, -.002f), new Vector3(.0003f, -.0001f, -.002f),
                new Vector3(0, -.00005f, -.002f)
            };
            var hit = Fit(fit);
            var cached = SurfaceContact.Find(layer, hit, c, refine, reference);
            var cold = SurfaceContact.Find(layer, hit, c, refine);
            CollectionAssert.AreEqual(cold.Planes, cached.Planes);
            CollectionAssert.AreEquivalent(cold.Depth, cached.Depth);
            if (refine)
            {
                Assert.IsTrue(cached.Depth.TryGetValue(1, out var depth));
                Assert.Greater(depth, .001f);
            }
            else
                Assert.IsTrue(cached.Planes.Any(p => p.C == 3 && p.Limit < -.001f));
        }

        [Test]
        public void FoldSupportUsesConnectedClothWithoutChangingMeshNormals()
        {
            var across = new Vector3(0, -1, .1f).normalized;
            var cloth = Renderer("Lining", new[] {
                new Vector3(-.001f, 0, 0), new Vector3(.001f, 0, 0),
                new Vector3(0, .01f, 0), new Vector3(0, -.0001f, -.001f),
                new Vector3(-.001f, 0, -.0005f), new Vector3(.001f, 0, -.0005f),
                new Vector3(0, .01f, -.0005f)
            }, new[] { Vector3.forward, Vector3.forward, Vector3.forward, across, across, across, across });
            cloth.sharedMesh.triangles = new[] { 0, 1, 2, 1, 0, 3, 4, 5, 6 };
            var c = Contact(Body(), Clothing());
            var rig = new ContactRig(root.transform, c);
            var g = new SurfaceGraph(cloth);
            var original = g.N.ToArray();
            var baseSurface = new ContactSurface(g, cloth, rig, c, true, null);
            Interleave(c, 0, cloth);
            var layer = new ContactSurface(g, cloth, rig, c, true, null);
            AssertVector(across, baseSurface.Direction[3]);
            Assert.Greater(layer.Direction[3].z, .9f);
            for (int i = 4; i <= 6; i++)
                AssertVector(across, layer.Direction[i]);
            CollectionAssert.AreEqual(original, g.N);
        }

        [Test]
        public void FoldSupportRejectsOppositeFacesAndNonManifoldEdges()
        {
            var side = new Vector3(.8f, 0, .6f);
            var lining = Renderer("Joined panels", new[] {
                Vector3.zero, Vector3.right * .001f, Vector3.up * .01f,
                Vector3.down * .01f, Vector3.forward * .01f, Vector3.left * .001f
            }, new[] { Vector3.forward, side, side, side, side, Vector3.back });
            // Three panels share the short 0-1 edge. The only other short
            // edge at 0 joins the opposite side of a fold.
            lining.sharedMesh.triangles = new[] { 0, 1, 2, 1, 0, 3, 0, 1, 4, 0, 2, 5 };
            var c = Contact(Body(), Clothing());
            Interleave(c, 0, lining);
            var rig = new ContactRig(root.transform, c);
            var layer = new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null);
            AssertVector(Vector3.forward, layer.Direction[0]);
            AssertVector(Vector3.back, layer.Direction[5]);
        }

        [Test]
        public void FoldProjectionInvalidatesAnUnmovedNeighborOnNormalChanges()
        {
            var lining = Renderer("Lining", new[] {
                Vector3.zero, Vector3.right * .002f, Vector3.up * .002f, Vector3.down * .002f
            });
            lining.sharedMesh.triangles = new[] { 0, 1, 2, 1, 0, 3 };
            var hem = Clothing(-.001f);
            var c = Contact(Body(), hem);
            Interleave(c, 0, lining);
            var rig = new ContactRig(root.transform, c);
            ContactSurface Sample() => new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null);
            var before = Sample();
            var outer = new ContactSurface(new SurfaceGraph(hem), hem, rig, c, false, null);
            var fit = new GarmentFit(outer, new[] { before }, c, 0);
            var reference = new ContactProjection(before, fit, c, false);
            SurfaceContact.Find(before, fit, c, false, reference);

            // Face 0 has the same vertices and normals. Its support changes
            // through the edge shared with face 1, so its rows must be rebuilt.
            var normals = lining.sharedMesh.normals;
            normals[3] = new Vector3(0, -.8f, .6f);
            lining.sharedMesh.normals = normals;
            var after = Sample();
            Assert.AreNotEqual(before.Direction[0], after.Direction[0]);
            var cached = SurfaceContact.Find(after, fit, c, false, reference);
            Assert.AreEqual(0, cached.ReusedFaces);
            CollectionAssert.AreEqual(SurfaceContact.Find(after, fit, c, false).Planes, cached.Planes);
        }

        [Test]
        public void ReversedLiningUsesTheSupportBelowInsteadOfPullingThroughTheCover()
        {
            var body = Body();
            var lining = Clothing(.001f);
            lining.sharedMesh.normals = Enumerable.Repeat(Vector3.back, 3).ToArray();
            var cover = Clothing(.004f);
            var c = Contact(body, cover);
            Interleave(c, .5f, lining).ApplyPressure = true;
            var rig = new ContactRig(root.transform, c);
            var g = new SurfaceGraph(lining);
            var layer = new ContactSurface(g, lining, rig, c, true, null);
            ContactSurface Fitted()
            {
                var low = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
                var fit = new GarmentFit(new ContactSurface(g, lining, rig, c, false, null), new[] { low }, c, 0);
                return layer.WithFit(new SurfaceGraph(g, fit));
            }
            var outside = new GarmentFit(new ContactSurface(new SurfaceGraph(cover), cover, rig, c, false, null),
                                         new[] { layer }, c, 0);
            var inward = Fitted();
            var reference = new ContactProjection(inward, outside, c, false);
            Assert.IsEmpty(SurfaceContact.Find(inward, outside, c, false, reference).Planes);

            // Change only the supporting direction. The projection on the
            // unchanged lining must now be recomputed, including on replay.
            body.sharedMesh.normals = Enumerable.Repeat(Vector3.back, 3).ToArray();
            var outward = Fitted();
            var hit = SurfaceContact.Find(outward, outside, c, false, reference);
            Assert.IsTrue(hit.Planes.Any(p => p.Limit < -.002f));
            CollectionAssert.AreEqual(SurfaceContact.Find(outward, outside, c, false).Planes, hit.Planes);

            var edge = Fitted();
            edge.G.FitDirection[0] = Vector3.zero;
            edge.G.FitDirection[1] = edge.G.FitDirection[2] = Vector3.forward;
            Assert.IsNotEmpty(SurfaceContact.Find(edge, outside, c, false).Planes);
        }

        [TestCase(.5f)]
        [TestCase(10000f)]
        public void FoldoverGuardLimitsOnlyTheLoadAboveAnAlreadySafeFit(float compression)
        {
            var lining = Renderer("Strip", new[] { Vector3.zero, Vector3.right, Vector3.up });
            var g = new SurfaceGraph(lining);
            var pull = Vector3.back * .003f;
            var fit = new[] { pull, pull, pull + Vector3.down * .6f };
            var extra = new[] { Vector3.zero, Vector3.zero, Vector3.down * compression };
            var original = fit.ToArray();
            Assert.IsNull(SurfaceOrientation.Limit(g, fit));
            var scale = SurfaceOrientation.Limit(g, extra, fit);
            Assert.IsNotNull(scale);
            Assert.Less(scale[2], 1);
            CollectionAssert.AreEqual(original, fit);
            var total = fit.Zip(extra, (a, b) => a + b).ToArray();
            Assert.IsNull(SurfaceOrientation.Limit(g, total));
            foreach (var v in total)
                Assert.AreEqual(pull.z, v.z);
        }

        [Test]
        public void APressingLayerUsesItsOwnPairOfSharedHandles()
        {
            var c = Contact(Body(), Clothing(.007f));
            c.PullOuterMeshIn = true;
            var first = Clothing(.002f);
            var second = Clothing(.004f);
            Interleave(c, .3f, first).ApplyPressure = true;
            Interleave(c, .7f, second).ApplyPressure = true;
            c.ClearanceMm = .8f;
            var gaps = new[] { .3f, .7f, .8f };
            foreach (var r in new[] { first, second })
            {
                int i = c.LayerOf(r);
                float inner = LayerPressure.InnerTarget(c, i, -2);
                Assert.AreEqual(ContactRangeControl.Position(-2, gaps, i - 1), inner, 1e-6f);
                Assert.AreEqual(ContactRangeControl.Position(-2, gaps, i), inner + c.GetFitGapMm(r), 1e-6f);
            }
            c.PullOuterMeshIn = false;
            Assert.AreEqual(1, LayerPressure.InnerTarget(c, 1, 1));
        }

        [Test]
        public void PressureWeightsFollowRenderersAndRemainIndependentOfSoftness()
        {
            var a = Clothing(.001f);
            var b = Clothing(.002f);
            var c = Contact(Clothing(0));
            var layer = Interleave(c, .5f, a, b);
            layer.ApplyPressure = true;
            layer.MeshSettings.Add(new ContactLayerMeshSettings
                { Renderer = a, PressureWeight = .25f, SoftnessScale = .75f });
            using var data = new UnityEditor.SerializedObject(c);
            var row = data.FindProperty(nameof(c.AdditionalLayers)).GetArrayElementAtIndex(0);
            var list = row.FindPropertyRelative(nameof(layer.MeshSettings));
            LayerMeshControl.Set(list, b, true, false, .5f);
            data.ApplyModifiedPropertiesWithoutUndo();
            layer = c.AdditionalLayers[0];
            layer.Meshes.Reverse();
            Assert.AreEqual(1, layer.PressureWeightFor(b));
            Assert.AreEqual(.25f, layer.PressureWeightFor(a));
            Assert.AreEqual(.75f, c.GetSoftnessScale(a));
            layer.ApplyPressure = false;
            Assert.AreEqual(0, layer.PressureWeightFor(a));
            layer.ApplyPressure = true;
            Assert.AreEqual(.25f, layer.PressureWeightFor(a));
            layer.MeshSettings[0].PressureWeight = 0;
            CollectionAssert.AreEqual(new[] { b }, ContactGroup.PressingLayers(c));
            layer.MeshSettings[1].PressureWeight = 0;
            Assert.IsEmpty(ContactGroup.Collect(new[] { c }));
        }

        [Test]
        public void PartialLayerPressureScalesOnceAndInvalidatesTheSolve()
        {
            var body = Clothing(0);
            var shirt = Clothing(.0005f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.EdgePressure = false;
            c.Tension = 0;
            c.CompressionMm = 2;
            c.BaseSoftness = 1;
            var layer = Interleave(c, .5f, shirt);
            layer.ApplyPressure = true;
            var settings = new ContactLayerMeshSettings { Renderer = shirt };
            layer.MeshSettings.Add(settings);
            var cache = new ContactSolveCache(1024 * 1024);

            float Run(float weight, int expectedHits)
            {
                settings.PressureWeight = weight;
                var batch = new ContactBatch(c, root.transform, 0) { Cache = cache };
                try
                {
                    batch.Run();
                    Assert.AreEqual(expectedHits, batch.CachedMasks);
                    float z = Bake(body)[0].z;
                    Assert.AreEqual(.0005f, Bake(shirt)[0].z - z, .00002f);
                    return z;
                }
                finally
                {
                    foreach (var output in batch.Outputs) output.Restore();
                }
            }

            float full = Run(1, 0);
            Assert.Less(full, -.001f);
            Assert.AreEqual(full * .5f, Run(.5f, 0), .00002f);
            Assert.AreEqual(full * .5f, Run(.5f, 1), .00002f);
            Assert.AreEqual(full, Run(1, 1), 1e-6f);
        }

        [Test]
        public void ZeroLayerPressureStillReceivesAnOuterLoad()
        {
            var body = Clothing(0);
            var shirt = Clothing(.0005f);
            var coat = Clothing(-.002f);
            var c = Contact(body, coat);
            var layer = Interleave(c, .5f, shirt);
            var passive = Solve(c);
            float expected = Bake(shirt)[0].z;
            float baseHeight = Bake(body)[0].z;
            foreach (var output in passive.Outputs) output.Restore();
            layer.ApplyPressure = true;
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = shirt, PressureWeight = 0 });
            var weighted = Solve(c);
            Assert.IsTrue(weighted.Outputs.Any(o => o.Original == shirt));
            Assert.Less(expected, -.001f);
            Assert.AreEqual(expected, Bake(shirt)[0].z, 1e-6f);
            Assert.AreEqual(baseHeight, Bake(body)[0].z, 1e-6f);
            Assert.GreaterOrEqual(expected - baseHeight, .00048f);
        }

        [Test]
        public void LayerPressureDragUpdatesBothSurfacesAndRestoresTheExactFit()
        {
            var body = Clothing(0);
            var shirt = Clothing(.0005f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 3;
            var layer = Interleave(c, .5f, shirt);
            layer.ApplyPressure = true;
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = shirt, PressureWeight = .75f });
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                ContactDragPreview.ShowWeight(c, shirt, .25f);
                Assert.AreEqual(2, batch.Outputs.Count);
                foreach (var output in batch.Outputs)
                {
                    Assert.NotNull(output.Draft);
                    Assert.Greater(output.Draft.vertices[0].z, output.Result.vertices[0].z + .0001f);
                }
                ContactDragPreview.ShowWeight(c, shirt, .75f);
                Assert.IsTrue(batch.Outputs.All(o => o.Draft == null));
            }
            finally
            {
                foreach (var output in batch.Outputs) output.Restore();
            }
        }

        [Test]
        public void ASharedLayerRequiresMatchingPressureWeights()
        {
            var body = Clothing(0);
            var shirt = Clothing(.0005f);
            var a = Contact(body, Clothing(.002f));
            var b = Contact(body, Clothing(.003f));
            Interleave(a, .5f, shirt).ApplyPressure = true;
            var second = Interleave(b, .5f, shirt);
            second.ApplyPressure = true;
            Assert.AreEqual(1, ContactGroup.Collect(new[] { a, b }).Count);
            second.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = shirt, PressureWeight = .5f });
            Assert.AreEqual(2, ContactGroup.Collect(new[] { a, b }).Count);
        }

        [Test]
        public void PressureIsOptInAndWorksWithoutIndependentOuterRenderers()
        {
            var body = Clothing(0);
            var shirt = Clothing(.003f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 3;
            c.ClearanceMm = 6;
            var layer = Interleave(c, .4f, shirt);
            Assert.IsFalse(layer.ApplyPressure);
            Assert.IsEmpty(ContactGroup.Collect(new[] { c }));
            layer.ApplyPressure = true;
            Assert.AreEqual(1, ContactGroup.Collect(new[] { c }).Count);
            Solve(c);
            Assert.Less(Bake(body)[0].z, -.0005f);
            Assert.Less(Bake(shirt)[0].z, 0);
            Assert.That(Bake(shirt)[0].z - Bake(body)[0].z, Is.EqualTo(.0004f).Within(.00005f));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ActiveLiningFollowsItsOwnToggleUnderAHiddenOuter(bool active)
        {
            var body = Clothing(0);
            var shirt = Clothing(.003f);
            var coat = Clothing(-.003f);
            body.name = "Base";
            shirt.name = "Shirt";
            coat.name = "Coat";
            coat.enabled = false;
            var c = Contact(body, coat);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 3;
            Interleave(c, .5f, shirt).ApplyPressure = active;
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Shirt", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            Solve(c, services);
            Assert.AreEqual(active ? 1 : 0, body.sharedMesh.blendShapeCount);
            if (active)
            {
                Assert.Less(Bake(body)[0].z, -.0005f);
                body.SetBlendShapeWeight(0, 0);
            }
            Assert.AreEqual(0, Bake(body)[0].z, .00001f);
            Assert.AreEqual(-.003f, Bake(coat)[0].z, .00001f);
        }

        [Test]
        public void PressingLayersDoNotLoadPeersAndHonorRigidOverrides()
        {
            var body = Clothing(0);
            var shirt = Clothing(.003f);
            var peer = Clothing(.002f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 3;
            var layer = Interleave(c, .5f, shirt, peer);
            layer.ApplyPressure = true;
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = peer, SoftnessScale = 0 });
            Solve(c);
            Assert.Less(Bake(body)[0].z, -.0005f);
            Assert.Less(Bake(shirt)[0].z, 0);
            Assert.AreEqual(.002f, Bake(peer)[0].z, 1e-6f);
        }

        [Test]
        public void PressureOnAnInitiallyClearLayerDoesNotCreateInitialCrossings()
        {
            var body = Clothing(0);
            var r = Clothing(.002f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 4;
            Interleave(c, .3f, r).ApplyPressure = true;
            var rig = new ContactRig(root.transform, c);
            var low = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
            var g = new SurfaceGraph(r);
            var fit = new GarmentFit(new ContactSurface(g, r, rig, c, false, null), new[] { low }, c, 0);
            Assert.Less(fit.Fitted[0].z, 0);
            var high = new ContactSurface(g, r, rig, c, true, null).WithFit(new SurfaceGraph(g, fit));
            Assert.IsEmpty(SurfaceContact.InitialCrossings(low, high, .0003f, .015f));
        }

        [Test]
        public void ActiveLayerCombinesItsFitAndHigherLoadsWithinItsTravelBudget()
        {
            var body = Clothing(0);
            var shirt = Clothing(.002f);
            var strap = Clothing(-.0035f);
            var c = Contact(body, strap);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 2;
            c.MaximumIndentMm = 5;
            Interleave(c, .5f, shirt).ApplyPressure = true;
            Solve(c);
            float z = Bake(shirt)[0].z;
            Assert.Less(z, -.0015f);
            Assert.GreaterOrEqual(z, -.00301f);
            Assert.GreaterOrEqual(z - Bake(body)[0].z, .00048f);
        }

        [Test]
        public void ActiveLayerDragsAndSubdividesWithoutADuplicateOutput()
        {
            var body = Clothing(0);
            var shirt = Clothing(.003f);
            var c = Contact(body);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 3;
            c.AdaptiveTessellation = true;
            c.AdditionalTriangles = 128;
            Interleave(c, .5f, shirt).ApplyPressure = true;
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                Assert.Greater(batch.TrianglesAdded, 0);
                Assert.AreEqual(2, batch.Outputs.Count);
                var garment = batch.Outputs.Single(o => o.Original == shirt);
                var exact = garment.Result.vertices[0];
                ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { Fit = 0 });
                Assert.NotNull(garment.Draft);
                Assert.Greater(garment.Draft.vertices[0].z, exact.z + .0001f);
                ContactDragPreview.End(c);
                Assert.IsNull(garment.Draft);
            }
            finally
            {
                foreach (var o in batch.Outputs)
                    o.Restore();
            }
        }

        [Test]
        public void PerRendererSoftnessScalesAfterMasksAndSurvivesReorder()
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var trim = Clothing(.0006f);
            var c = Contact(body, Clothing(.003f));
            var layer = Interleave(c, .5f, lining, trim);
            c.Masks.Add(new ContactRegion { Control = ContactControl.Softness, Center = root.transform,
                                            Size = Vector3.one, Value = .75f });
            c.InnerMeshSettings.Add(new ContactLayerMeshSettings { Renderer = body, SoftnessScale = .5f });
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = trim, SoftnessScale = 2 });
            layer.Meshes.Reverse();
            var rig = new ContactRig(root.transform, c);
            ContactSurface Surface(SMR r) => new ContactSurface(new SurfaceGraph(r), r, rig, c, true, null);
            Assert.AreEqual(.375f, Surface(body).Softness[0]);
            Assert.AreEqual(.75f, Surface(lining).Softness[0]);
            Assert.AreEqual(1, Surface(trim).Softness[0]);
            layer.MeshSettings[0].SoftnessScale = float.NaN;
            Assert.AreEqual(1, c.GetSoftnessScale(trim));

            using var data = new UnityEditor.SerializedObject(c);
            var row = data.FindProperty(nameof(c.AdditionalLayers)).GetArrayElementAtIndex(0);
            var settings = row.FindPropertyRelative(nameof(layer.MeshSettings));
            LayerMeshControl.Set(settings, lining, true, false, 1);
            data.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreEqual(1, c.GetSoftnessScale(lining));
            Assert.IsTrue(c.AdditionalLayers[0].FixesInitialPenetration(lining));
        }

        [TestCase(0f, .5f, .6f, 1f, 0f)]
        [TestCase(1f, .5f, .6f, 1f, .004f)]
        [TestCase(1f, 1.7f, .6f, 1f, .0032f)]
        [TestCase(0f, 1.7f, .6f, 1f, .0012f)]
        [TestCase(0f, 5f, .6f, 1f, .0024f)]
        [TestCase(1f, .5f, .6f, .5f, .002f)]
        [TestCase(1f, .5f, .6f, 0f, 0f)]
        public void PressureCrossesOnlyTheSeatedPartOfALining(float backing, float gapMm,
                                                             float softness, float scale, float expected)
        {
            var body = Clothing(0);
            var lining = Clothing(gapMm * .001f);
            var c = Contact(body, Clothing(.01f));
            c.BaseSoftness = softness;
            var layer = Interleave(c, .5f, lining);
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = lining, SoftnessScale = scale });
            c.Masks.Add(new ContactRegion { Renderer = body, Control = ContactControl.Softness,
                                            Center = root.transform, Size = Vector3.one, Value = backing });
            var rig = new ContactRig(root.transform, c);
            ContactSurface Surface(SMR r) => new ContactSurface(new SurfaceGraph(r), r, rig, c, true, null);
            var stack = new[] { Surface(lining), Surface(body) };
            var pressure = new LayerPressure(stack, c, 1);
            pressure.Sample(0, stack, 0, 0, new Vector3(.25f, .25f, .5f), Vector3.forward, .015f);
            Assert.AreEqual(expected, pressure.Indent(0, .004f), 1e-6f);
        }

        [Test]
        public void SeatedLayersAccumulateResistanceInLayerOrder()
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var shell = Clothing(.001f);
            var c = Contact(body, Clothing(.01f));
            c.BaseSoftness = .6f;
            Interleave(c, .5f, lining).MeshSettings.Add(
                new ContactLayerMeshSettings { Renderer = lining, SoftnessScale = .5f });
            Interleave(c, .5f, shell).MeshSettings.Add(
                new ContactLayerMeshSettings { Renderer = shell, SoftnessScale = .25f });
            c.Masks.Add(new ContactRegion { Renderer = body, Control = ContactControl.Softness,
                                            Center = root.transform, Size = Vector3.one, Value = 1 });
            var rig = new ContactRig(root.transform, c);
            ContactSurface Surface(SMR r) => new ContactSurface(new SurfaceGraph(r), r, rig, c, true, null);
            var surfaces = new[] { Surface(shell), Surface(body), Surface(lining) };
            var pressure = new LayerPressure(surfaces, c, 1);
            pressure.Sample(0, surfaces, 0, 0, new Vector3(.25f, .25f, .5f), Vector3.forward, .015f);
            // A resistance of one from the lining and three from the shell
            // acts in parallel with the unit resistance of the backing.
            Assert.AreEqual(.0008f, pressure.Indent(0, .004f), 1e-6f);
        }

        [Test]
        public void RigidIntermediateRendererStaysFixedAndStopsThePull()
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var garment = Clothing(.004f);
            var c = Contact(body, garment);
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.EdgePressure = false;
            c.CompressionMm = 5;
            c.Tension = 1;
            var layer = Interleave(c, .5f, lining);
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = lining, SoftnessScale = 0 });
            Solve(c);
            foreach (var p in Bake(lining))
                Assert.AreEqual(.0005f, p.z, .000001f);
            foreach (var p in Bake(garment))
                Assert.GreaterOrEqual(p.z, .000999f);
            foreach (var p in Bake(body))
                Assert.AreEqual(0, p.z, .000001f);
        }

        [TestCase(false, .001f, 0f)]
        [TestCase(true, .001f, .0015f)]
        [TestCase(true, -.0001f, 0f)]
        public void InitialPenetrationUsesTheSelectedFaceAndOriginalOrder(bool fix, float start, float expected)
        {
            // No upper vertex falls near the lower triangle. Vertex-only
            // attachments cannot separate the pinned lower surface here.
            var lower = Clothing(start);
            var selected = Body();
            var peer = Body();
            var c = Contact(lower, Clothing(.008f));
            var layer = Interleave(c, .5f, selected, peer);
            Assert.IsFalse(layer.FixesInitialPenetration(selected));
            if (fix)
                layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = selected, FixInitialPenetration = true });
            c.Masks.Add(new ContactRegion { Renderer = lower, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            Solve(c);
            Assert.AreEqual(start, Bake(lower)[0].z, 1e-6f);
            Assert.AreEqual(0, Bake(peer)[0].z, 1e-6f);
            var p = Bake(selected);
            Assert.That((p[0].z + p[1].z + 2 * p[2].z) * .25f, Is.EqualTo(expected).Within(.00004f));
        }

        [TestCase("Pin")] [TestCase("Travel")] [TestCase("Garment")] [TestCase("MissingLayer")]
        public void InitialPenetrationHonorsLimitsAndLayerIdentity(string limit)
        {
            var low = Clothing(.001f);
            var high = Body();
            var c = Contact(low, Clothing(limit == "Garment" ? .0008f : .008f));
            if (limit == "MissingLayer")
            {
                var absent = Clothing(.001f);
                absent.enabled = false;
                Interleave(c, .5f, absent);
            }
            var layer = Interleave(c, .5f, high);
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = high, FixInitialPenetration = true });
            if (limit == "Travel")
                c.MaximumBulgeMm = .3f;
            if (limit == "Pin")
                c.Masks.Add(new ContactRegion { Renderer = high, Control = ContactControl.Pin,
                                               Center = root.transform, Size = Vector3.one * 100 });
            Solve(c);
            float peak = Bake(high).Max(p => p.z);
            if (limit == "Pin" || limit == "MissingLayer")
                Assert.AreEqual(0, peak, 1e-6f);
            else
                Assert.That(peak, Is.InRange(.00029f, .00031f));
        }

        [Test]
        public void InitialPenetrationRespectsRendererOverridesAcrossEditsAndGrouping()
        {
            var inner = Clothing();
            var original = Clothing();
            var other = Clothing();
            var a = Contact(inner, Clothing());
            var b = Contact(inner, Clothing());
            var first = Interleave(a, .5f, original, other);
            Interleave(b, .5f, original, other);
            var serialized = new UnityEditor.SerializedObject(a);
            var row = serialized.FindProperty(nameof(a.AdditionalLayers)).GetArrayElementAtIndex(0);
            var settings = row.FindPropertyRelative(nameof(ContactLayer.MeshSettings));
            var meshes = row.FindPropertyRelative(nameof(ContactLayer.Meshes));
            LayerMeshControl.Set(settings, original, true, false, 1);
            LayerMeshControl.Set(settings, other, false, true, .4f);
            meshes.MoveArrayElement(0, 1);
            serialized.ApplyModifiedPropertiesWithoutUndo();
            first = a.AdditionalLayers[0];
            Assert.IsTrue(first.FixesInitialPenetration(first.Meshes[1]));
            Assert.IsFalse(first.FixesInitialPenetration(first.Meshes[0]));
            Assert.AreEqual(.4f, first.AttachmentFor(other));
            Assert.AreEqual(first.Attachment, first.AttachmentFor(original));
            Assert.AreEqual(2, ContactGroup.Collect(new[] { a, b }).Count);
            meshes.GetArrayElementAtIndex(1).objectReferenceValue = Clothing();
            LayerMeshControl.Prune(settings, meshes);
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreEqual(other, a.AdditionalLayers[0].MeshSettings.Single().Renderer);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PreviewUsesVisibleProxiesWhileBuildOmitsEditorOnlyLayers(bool sync)
        {
            var body = Clothing(0);
            var lining = Clothing(.0003f);
            var garment = Clothing(-.001f);
            var extra = Clothing(-.004f);
            var parent = new GameObject("Temporary lining");
            parent.transform.SetParent(root.transform, false);
            parent.tag = "EditorOnly";
            lining.transform.SetParent(parent.transform, false);
            extra.tag = "EditorOnly";
            var c = Contact(body, garment, extra);
            c.SyncVisibility = sync;
            Interleave(c, .4f, lining);

            var proxies = new[] { body, lining, garment, extra }.ToDictionary(r => r, r => r);
            proxies[extra] = Clothing(-.004f);
            proxies[lining] = Clothing(.0003f);
            float Preview(params SMR[] expected)
            {
                var batch = new ContactBatch(c, root.transform, 0, proxies: proxies);
                try
                {
                    CollectionAssert.AreEquivalent(expected, batch.Outputs.Select(o => o.Original));
                    batch.Run();
                    return Bake(body)[0].z;
                }
                finally
                {
                    foreach (var output in batch.Outputs)
                        output.Restore();
                }
            }

            // The incoming proxy can differ from the source after a previous filter.
            extra.enabled = false;
            float full = Preview(body, lining, garment, extra);
            extra.enabled = true;
            proxies[extra].enabled = false;
            float withoutExtra = Preview(body, lining, garment);
            Assert.Less(full, withoutExtra - .001f);
            proxies[lining].enabled = false;
            float visibleOnly = Preview(body, garment);
            Assert.Less(withoutExtra, visibleOnly - .0002f);

            var build = Solve(c);
            CollectionAssert.AreEquivalent(new[] { body, garment }, build.Outputs.Select(o => o.Original));
            Assert.AreEqual(visibleOnly, Bake(body)[0].z, .000001f);
        }

        [Test]
        public void PreviewIncludesEditorOnlyOwnersAndSelectedEdges()
        {
            var body = Clothing(0);
            var garment = Clothing(.003f);
            var c = Contact(body, garment);
            root.tag = "EditorOnly";
            Assert.IsEmpty(ContactGroup.Collect(new[] { c }));
            Assert.AreEqual(1, ContactGroup.Collect(new[] { c }, preview: true).Count);
            c.EdgePressure = true;
            c.BoundarySelection = ContactEdgeMode.SelectedLoops;
            var mesh = garment.sharedMesh;
            c.SelectedLoops.Add(new ContactEdge { Renderer = garment, Vertex = 0, LocalPoint = mesh.vertices[0],
                Topology = EdgeInfluence.Topology(mesh.vertexCount, mesh.triangles) });
            var proxies = new[] { body, garment }.ToDictionary(r => r, r => r);
            Assert.IsEmpty(new ContactTopology(c, root.transform).Loops);
            Assert.IsNotEmpty(new ContactTopology(c, root.transform, proxies).Loops);
            garment.enabled = false;
            Assert.IsEmpty(new ContactTopology(c, root.transform, proxies).Loops);
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(5)]
        public void StackReservesEveryGapWithOneFixedOuter(int count)
        {
            var inner = Clothing(0);
            var outer = Clothing(-.001f);
            var c = Contact(inner, outer);
            var original = outer.sharedMesh;
            for (int i = 0; i < count; i++)
                Interleave(c, .25f + .05f * i, Clothing(.0002f * (i + 1)));
            var batch = Solve(c);
            Assert.AreSame(original, outer.sharedMesh);
            Assert.AreEqual(count + 2, batch.Outputs.Count);
            float lower = Bake(inner)[0].z;
            foreach (var layer in c.AdditionalLayers)
            {
                float upper = Bake(layer.Meshes[0])[0].z;
                Assert.GreaterOrEqual(upper - lower, layer.GapMm * .001f - .00001f);
                lower = upper;
            }
            Assert.LessOrEqual(lower, -.00149f);
        }

        [Test]
        public void LayerScopeSkipsUncoveredSurfacesAndPeers()
        {
            var inner = Clothing(0);
            var untouched = Clothing(0);
            untouched.rootBone.localPosition = Vector3.right;
            var previous = untouched.sharedMesh;
            var one = Clothing(.0004f);
            var two = Clothing(.0004f);
            var c = Contact(inner, Clothing(-.001f));
            c.InnerMeshes.Add(untouched);
            Interleave(c, .45f, one, two);
            Solve(c);
            Assert.AreSame(previous, untouched.sharedMesh);
            Assert.AreEqual(Bake(one)[0].z, Bake(two)[0].z, .00001f);
            Assert.GreaterOrEqual(Bake(one)[0].z - Bake(inner)[0].z, .00044f);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void IntermediateMeshesCanFollowTheSameBaseWithDifferentStrengths(bool overrideLoose)
        {
            var inner = Clothing(0);
            var fixedLayer = Clothing(0);
            var loose = Clothing(.001f);
            var fitted = Clothing(.001f);
            var c = Contact(inner, Clothing(.008f));
            var layer = Interleave(c, .5f, fixedLayer, loose, fitted);
            layer.Attachment = overrideLoose ? 1 : 0;
            layer.MeshSettings.Add(new ContactLayerMeshSettings
            {
                Renderer = overrideLoose ? loose : fitted, OverrideAttachment = true,
                Attachment = overrideLoose ? 0 : 1
            });
            c.Masks.Add(new ContactRegion { Renderer = fixedLayer, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            Solve(c);
            Assert.AreEqual(.001f, Bake(loose)[0].z, 1e-6f);
            Assert.Less(Bake(fitted)[0].z, .0009f);
            Assert.GreaterOrEqual(Bake(fitted)[0].z - Bake(inner)[0].z, .00049f);
        }

        [Test]
        public void IntermediateGapCanPushLiningAwayFromPinnedBase()
        {
            var inner = Clothing(0);
            var original = inner.sharedMesh;
            var lining = Clothing(.0001f);
            var c = Contact(inner, Clothing(.004f));
            Interleave(c, .6f, lining).Attachment = 0;
            c.Masks.Add(new ContactRegion { Renderer = inner, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            Solve(c);
            Assert.AreSame(original, inner.sharedMesh);
            Assert.GreaterOrEqual(Bake(lining)[0].z, .00059f);
        }

        [Test]
        public void DisabledLayerAndEmptyLayerReserveNothing()
        {
            var inner = Clothing(0);
            var lining = Clothing(.0001f);
            lining.enabled = false;
            var c = Contact(inner, Clothing(-.001f));
            Interleave(c, 3);
            Interleave(c, 2, lining);
            var batch = Solve(c);
            Assert.AreEqual(2, batch.Outputs.Count);
            Assert.AreEqual(-.0015f, Bake(inner)[0].z, .00001f);
        }

        [Test]
        public void AnimatedLiningProducesGatedGapAndRestoresBareContact()
        {
            var inner = Clothing(0);
            inner.name = "Inner";
            var lining = Clothing(.0001f);
            lining.name = "Lining";
            var c = Contact(inner, Clothing(-.001f));
            Interleave(c, .7f, lining);
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Lining", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            Solve(c, services);
            Assert.AreEqual(1, controller.Parameters.Count);
            Assert.AreEqual(1, inner.sharedMesh.blendShapeCount);
            Assert.LessOrEqual(Bake(inner)[0].z, -.00219f);
            inner.SetBlendShapeWeight(0, 0);
            Assert.AreEqual(-.0015f, Bake(inner)[0].z, .00001f);
        }

        [Test]
        public void AdjacentRangesShareHandlesAndPreserveUnrelatedGaps()
        {
            float fit = -2;
            var gaps = new[] { .25f, .75f, .5f };
            Assert.AreEqual(-3f, ContactRangeControl.Position(fit, gaps, 0));
            Assert.AreEqual(-1.5f, ContactRangeControl.Position(fit, gaps, 3));
            ContactRangeControl.SetPair(ref fit, gaps, 1, -3, -1);
            Assert.AreEqual(-3.25f, ContactRangeControl.Position(fit, gaps, 0));
            Assert.AreEqual(-3, ContactRangeControl.Position(fit, gaps, 1));
            Assert.AreEqual(-1, ContactRangeControl.Position(fit, gaps, 2));
            Assert.AreEqual(-.5f, ContactRangeControl.Position(fit, gaps, 3));
            ContactRangeControl.SetPair(ref fit, gaps, 2, 2, 3);
            CollectionAssert.AreEqual(new[] { .25f, 2f, 1f }, gaps);
            Assert.AreEqual(2, fit);
            Assert.AreEqual(-.25f, ContactRangeControl.Position(fit, gaps, 0));
        }

        [Test]
        public void LiningStillSeparatesWhenTheOutermostGarmentIsHidden()
        {
            var body = Clothing(0);
            var lining = Clothing(.0001f);
            var coat = Clothing(-.002f);
            var c = Contact(body, coat);
            Interleave(c, .5f, lining);
            coat.enabled = false;
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                Assert.GreaterOrEqual(Bake(lining)[0].z - Bake(body)[0].z, .00049f);
                Assert.AreEqual(-.002f, Bake(coat)[0].z, 1e-5f);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void SharedLayersRequireTheSameOrderAndGaps()
        {
            var inner = Clothing();
            var lining = Clothing();
            var a = Contact(inner, Clothing());
            var b = Contact(inner, Clothing());
            Interleave(a, .5f, lining);
            var extra = Interleave(b, .5f, lining);
            Assert.AreEqual(1, ContactGroup.Collect(new[] { a, b }).Count);
            extra.GapMm = .25f;
            Assert.AreEqual(2, ContactGroup.Collect(new[] { a, b }).Count);
            extra.Meshes.Add(inner);
            Assert.Throws<System.InvalidOperationException>(() => new ContactBatch(b, root.transform, 0));
        }

        private SurfaceContact.Recheck PullCheck(SMR garment, SMR lining, Vector3 pull)
        {
            var c = Contact(lining, garment);
            var rig = new ContactRig(root.transform, c);
            var moving = new ContactSurface(new SurfaceGraph(garment), garment, rig, c, false, null);
            var support = new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null);
            return new SurfaceContact.Recheck(moving, new GarmentFit(support), .0005f, .009f,
                                              Enumerable.Repeat(pull, moving.G.Count).ToArray());
        }

        [Test]
        public void ObliqueStrapSideAboveLiningDoesNotReleaseItsPull()
        {
            // The outside of a round cord can face sideways and down. A ray along
            // that normal hits the lining even though the entire cord is above it.
            var p = new[] { new Vector3(0, -.009f, .0007f), new Vector3(0, .009f, .0007f),
                            new Vector3(.0003f, 0, .0017f) };
            var normal = Vector3.Cross(p[1] - p[0], p[2] - p[0]).normalized;
            var garment = Renderer("Cord", p, Enumerable.Repeat(normal, p.Length).ToArray());
            var query = PullCheck(garment, Clothing(0), new Vector3(-.002f, 0, -.002f));
            Assert.IsEmpty(query.Sample(p));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FullySubmergedPullUsesTravelAlongTheSupportNormal(bool reverse)
        {
            var garment = Clothing(-.001f);
            if (reverse)
                garment.sharedMesh.normals = Enumerable.Repeat(Vector3.back, 3).ToArray();
            var query = PullCheck(garment, Body(), new Vector3(.004f, 0, -.003f));
            var rows = query.Sample(Bake(garment));
            Assert.IsNotEmpty(rows);
            foreach (var row in rows)
            {
                Assert.AreEqual(-.0015f, row.Limit, 1e-6f);
                Assert.AreEqual(.6f, row.Coeff.x + row.Coeff.y + row.Coeff.z, 1e-5f);
            }
        }

        [Test]
        public void PullRecheckIgnoresAnUnreachableSheetAndOutwardMotion()
        {
            var garment = Clothing(-.004f);
            var support = Body();
            var p = Bake(garment);
            // Both endpoints stay behind a different fold inside the search radius.
            Assert.IsEmpty(PullCheck(garment, support, .001f * Vector3.back).Sample(p));
            Assert.IsEmpty(PullCheck(garment, support, .005f * Vector3.forward).Sample(p));
        }

        [Test]
        public void PullRecheckOnlyUsesThePartAboveTheFiniteLining()
        {
            // The raised corner crosses the infinite plane outside the lining.
            // The opposite end stays on the same side throughout the pull.
            var p = new[] { new Vector3(-.01f, -.01f, -.005f), new Vector3(.01f, -.01f, -.005f),
                            new Vector3(0, .01f, .005f) };
            var lining = Renderer("Patch", new[] { new Vector3(-.001f, -.009f, 0),
                                                  new Vector3(.001f, -.009f, 0),
                                                  new Vector3(0, -.007f, 0) });
            Assert.IsEmpty(PullCheck(Renderer("Fold", p), lining, .001f * Vector3.back).Sample(p));
        }

        [Test]
        public void PullRecheckFindsADeepEdgeCrossingWithoutACornerInRange()
        {
            var p = new[] { new Vector3(-.005f, 0, -.02f), new Vector3(.005f, 0, -.02f),
                            new Vector3(0, 0, .02f) };
            var rows = PullCheck(Renderer("Fold", p), Clothing(0), .003f * Vector3.back).Sample(p);
            Assert.IsTrue(rows.Any(row => row.Limit < 0 && row.Coeff.z > 0 && row.Coeff.z < 1));
        }

        [Test]
        public void HiddenLiningRestoresBareFitEvenOverImmovableBacking()
        {
            var body = Clothing(0);
            var backing = Clothing(-.0001f);
            var lining = Clothing(.001f);
            var garment = Clothing(.003f);
            body.name = "Soft";
            backing.name = "Backing";
            lining.name = "Lining";
            garment.name = "Outer";
            var c = Contact(body, garment);
            c.InnerMeshes.Add(backing);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 2;
            foreach (var r in new[] { backing, lining })
                c.Masks.Add(new ContactRegion { Renderer = r, Control = ContactControl.Pin,
                                               Center = root.transform, Size = Vector3.one });
            var bare = Solve(c);
            float expected = Bake(garment)[0].z;
            foreach (var output in bare.Outputs)
                output.Restore();
            Assert.Less(expected, -.0001f);

            Interleave(c, .5f, lining);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Lining", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            Solve(c, services);
            Assert.Greater(Bake(garment)[0].z, .001f);
            Assert.AreEqual(1, garment.sharedMesh.blendShapeCount);
            garment.SetBlendShapeWeight(0, 0);
            Assert.AreEqual(expected, Bake(garment)[0].z, 1e-6f);
        }

        [Test]
        public void RemoteLiningDoesNotRelaxAnUncoveredPanelOfTheSameGarment()
        {
            var body = Body();
            var panel = Clothing(.003f).sharedMesh.vertices;
            var garment = Renderer("Panels", panel.Concat(panel.Select(v => v + Vector3.right)).ToArray());
            garment.sharedMesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            var c = Contact(body, garment);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 2;
            // A second, pinned base just below the soft surface leaves residual
            // pressure on the uncovered panel in the single-layer solve.
            var backing = Clothing(-.0001f);
            backing.rootBone.localPosition = Vector3.right;
            c.InnerMeshes.Add(backing);
            c.Masks.Add(new ContactRegion { Renderer = backing, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one * 4 });
            var bare = Solve(c);
            var baseline = Bake(garment);
            Assert.Less(baseline[3].z, 0);
            foreach (var output in bare.Outputs)
                output.Restore();
            var lining = Clothing(.001f);
            Interleave(c, .5f, lining);
            c.Masks.Add(new ContactRegion { Renderer = lining, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            Solve(c);
            var actual = Bake(garment);
            Assert.Greater(actual[0].z, .001f);
            for (int i = 3; i < 6; i++)
                Assert.AreEqual(baseline[i].z, actual[i].z, 1e-6f);
        }

        [Test]
        public void EdgeOnGarmentCrossingALiningStillReleases()
        {
            // Its projection is a line. Neither endpoint lies inside the support.
            var p = new[] { new Vector3(-.2f, 0, -.001f), new Vector3(.2f, 0, -.001f),
                            new Vector3(0, 0, .002f) };
            var garment = Renderer("Hem", p, Enumerable.Repeat(Vector3.down, p.Length).ToArray());
            var rows = PullCheck(garment, Clothing(0), .003f * Vector3.back).Sample(p);
            Assert.IsTrue(rows.Any(row => row.Limit < -.0014f && row.Coeff.x > 0 && row.Coeff.y > 0));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OuterPullStopsAtAThinPinnedLining(bool resolve)
        {
            var body = Clothing(0);
            var lining = Clothing(.001f);
            lining.sharedMesh.vertices = lining.sharedMesh.vertices
                .Select(p => new Vector3(p.x * .4f, p.y * .4f, p.z)).ToArray();
            var garment = Clothing(.003f);
            var c = Contact(body, garment);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 2;
            c.ResolvePenetration = resolve;
            Interleave(c, .4f, lining);
            c.Masks.Add(new ContactRegion { Renderer = lining, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            var solved = Solve(c);
            float center = Bake(garment).Average(v => v.z);
            Assert.AreEqual(.001f, Bake(lining)[0].z, 1e-6);
            Assert.LessOrEqual(center, .003001f);
            if (resolve)
            {
                Assert.Greater(center, .001f);
                Assert.LessOrEqual(solved.MaxResidual, .00025f);
            }
            else
                Assert.Less(center, .001f);
        }

        [Test]
        public void ChangingLiningVisibilityRestoresTheGarmentFit()
        {
            var body = Clothing(0);
            body.name = "Base";
            var lining = Clothing(.001f);
            lining.name = "Lining";
            var garment = Clothing(.003f);
            garment.name = "Outer";
            var c = Contact(body, garment);
            c.PullOuterMeshIn = true;
            c.CompressionMm = 2;
            Interleave(c, .4f, lining);
            c.Masks.Add(new ContactRegion { Renderer = lining, Control = ContactControl.Pin,
                                           Center = root.transform, Size = Vector3.one });
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Lining", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 1, 1, 0));
            Solve(c, services);
            Assert.AreEqual(1, controller.Parameters.Count);
            Assert.AreEqual(1, garment.sharedMesh.blendShapeCount);
            Assert.Greater(Bake(garment)[0].z, .001f);
            garment.SetBlendShapeWeight(0, 0);
            Assert.Less(Bake(garment)[0].z, .001f);
        }

        [Test]
        public void LayerGapDragUsesASeparateDraft()
        {
            var inner = Clothing(0);
            var c = Contact(inner, Clothing(-.001f));
            Interleave(c, .5f, Clothing(.0004f));
            using var drag = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = drag };
            try
            {
                batch.Run();
                drag.Register();
                var original = inner.sharedMesh;
                ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { LayerGaps = new[] { 1.5f } });
                var body = batch.Outputs.Single(o => o.Original == inner);
                Assert.NotNull(body.Draft);
                Assert.Less(body.Draft.vertices[0].z, original.vertices[0].z);
                Assert.AreSame(original, inner.sharedMesh);
                ContactDragPreview.End(c);
                Assert.IsNull(body.Draft);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }
    }
}
