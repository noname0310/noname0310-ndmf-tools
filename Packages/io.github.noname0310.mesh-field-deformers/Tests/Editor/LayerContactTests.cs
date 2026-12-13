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
