using System;
using System.Linq;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.preview;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private static ContactLayerMeshSettings FollowSurface(SMR source, params SMR[] targets) =>
            new ContactLayerMeshSettings { Renderer = source, SurfaceFollowers = targets.ToList() };

        [Test]
        public void FollowerTransportsBothSidesAndTangentialOffsetsWithoutScalingThickness()
        {
            var p = new[] { Vector3.zero, Vector3.right, Vector3.up };
            var faces = new[] { 0, 1, 2 };
            var field = new SurfaceNormalField(p, Enumerable.Repeat(Vector3.forward, 3).ToArray(), faces);
            var targets = new[] { new Vector3(.25f, .25f, .0005f), new Vector3(.25f, .25f, .005f),
                                  new Vector3(.25f, .25f, -.003f), new Vector3(-.02f, -.03f, .004f) };
            var binding = new SurfaceBinding(field, p, faces, targets);
            var delta = new Vector3[targets.Length];
            var position = new Vector3(2, 3, -1);
            var rotation = Quaternion.Euler(37, -18, 61);
            var motion = p.Select(v => position + rotation * (v * 2) - v).ToArray();
            binding.Transfer(p, motion, delta);
            for (int i = 0; i < targets.Length; i++)
            {
                var anchor = i == 3 ? Vector3.zero : new Vector3(.25f, .25f, 0);
                AssertVector(position + rotation * (targets[i] + anchor), targets[i] + delta[i]);
            }

            // A second pose can already be rotated by a synced input shape.
            // An unchanged contact must contribute exactly zero to that pose.
            var posed = p.Select(v => rotation * v).ToArray();
            binding.Transfer(posed, new Vector3[3], delta);
            CollectionAssert.AreEqual(new Vector3[targets.Length], delta);
            var turn = Quaternion.Euler(-25, 3, 9);
            binding.Transfer(posed, posed.Select(v => turn * v - v).ToArray(), delta);
            for (int i = 0; i < targets.Length; i++)
            {
                var before = rotation * targets[i];
                AssertVector(turn * before, before + delta[i]);
            }
        }

        [Test]
        public void FollowerRotationsRemainContinuousAcrossASplitUvEdge()
        {
            var p = new[] { Vector3.left, Vector3.right, Vector3.up, Vector3.left, Vector3.right, Vector3.down };
            var faces = new[] { 0, 1, 2, 4, 3, 5 };
            var field = new SurfaceNormalField(p, Enumerable.Repeat(Vector3.forward, p.Length).ToArray(), faces);
            var positions = new[] { new Vector3(0, .0001f, .005f), new Vector3(0, -.0001f, .005f) };
            var binding = new SurfaceBinding(field, p, faces, positions, new[] { 0, 1, 2, 0, 1, 5 });
            var motion = new Vector3[p.Length];
            motion[2] = motion[5] = Vector3.back * .4f;
            var delta = new Vector3[positions.Length];
            binding.Transfer(p, motion, delta);
            Assert.Less(Vector3.Distance(delta[0], delta[1]), .00001f);
            for (int i = 0; i < positions.Length; i++)
            {
                var anchor = new Vector3(0, positions[i].y, -.00004f);
                Assert.AreEqual(.005f, Vector3.Distance(positions[i] + delta[i], anchor), 1e-7f);
            }
        }

        [Test]
        public void FollowerKeepsFiniteBarycentricTravelWhenAFaceCollapses()
        {
            var p = new[] { Vector3.zero, Vector3.right, Vector3.up };
            var faces = new[] { 0, 1, 2 };
            var field = new SurfaceNormalField(p, Enumerable.Repeat(Vector3.forward, 3).ToArray(), faces);
            var map = new SurfaceBinding(field, p, faces, new[] { new Vector3(.25f, .5f, .005f) });
            var delta = new Vector3[1];
            map.Transfer(p, p.Select(x => -x).ToArray(), delta);
            AssertVector(new Vector3(-.25f, -.5f, 0), delta[0]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FollowersUseRefinedInputWithoutChangingTheSolveOrTheSourceAssets(bool refined)
        {
            var body = Clothing(0);
            var outfit = Clothing(-.002f);
            var c = Contact(body, outfit);
            c.AdaptiveTessellation = refined;
            var original = body.sharedMesh;
            var bounds = body.localBounds;
            var control = Solve(c);
            var expected = body.sharedMesh;
            body.sharedMesh = original;
            body.localBounds = bounds;
            var patch = Clothing(.0005f);
            var trim = Clothing(.005f);
            trim.sharedMesh.normals = Enumerable.Repeat(Vector3.back, 3).ToArray();
            var authored = patch.sharedMesh;
            var initial = authored.vertices;
            c.InnerMeshSettings.Add(FollowSurface(body, patch, trim, patch, null));
            var run = Solve(c);
            Assert.AreEqual(control.Poses, run.Poses);
            Assert.AreEqual(control.TrianglesAdded, run.TrianglesAdded);
            Assert.AreEqual(4, run.Outputs.Count);
            CollectionAssert.AreEqual(expected.vertices, body.sharedMesh.vertices);
            CollectionAssert.AreEqual(expected.triangles, body.sharedMesh.triangles);
            CollectionAssert.AreEqual(initial, authored.vertices);
            Assert.AreNotSame(authored, patch.sharedMesh);
            Assert.AreEqual(3, patch.sharedMesh.vertexCount);
            var b = Bake(body);
            var p = Bake(patch);
            var t = Bake(trim);
            for (int i = 0; i < 3; i++)
            {
                Assert.AreEqual(.0005f, p[i].z - b[i].z, .00001f);
                Assert.AreEqual(.005f, t[i].z - b[i].z, .00001f);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FollowerSharesTheSourceAnimationWithoutAddingVisibilitySwitches(bool gated)
        {
            var body = Clothing(0);
            body.name = "Body";
            var garment = Clothing(.0005f);
            garment.name = "Outfit";
            var patch = Clothing(.001f);
            patch.name = "Patch";
            var size = Enumerable.Repeat(Vector3.forward * .003f, 3).ToArray();
            body.sharedMesh.AddBlendShapeFrame("Size", 100, size, null, null);
            patch.sharedMesh.AddBlendShapeFrame("Synced", 100, size, null, null);
            var c = Contact(body, garment);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Body", typeof(SMR), "blendShape.Size", AnimationCurve.Linear(0, 0, 1, 100));
            clip.SetFloatCurve("Patch", typeof(SMR), "blendShape.Synced", AnimationCurve.Linear(0, 0, 1, 100));
            clip.SetFloatCurve("Patch", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            if (gated)
                clip.SetFloatCurve("Outfit", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            var result = Solve(c, services);
            Assert.AreEqual(2, result.Poses);
            Assert.AreEqual(2, result.Shapes);
            Assert.AreEqual(gated ? 2 : 0, controller.Parameters.Count);
            Assert.AreEqual(gated ? 2 : 1, controller.Layers.Count());
            Assert.AreEqual(2, patch.sharedMesh.blendShapeCount);
            Assert.AreEqual("Synced", patch.sharedMesh.GetBlendShapeName(0));
            Assert.AreEqual(0, patch.GetBlendShapeWeight(0));
            Assert.IsTrue(patch.enabled);
            foreach (var r in new[] { body, patch })
            {
                r.SetBlendShapeWeight(0, 100);
                r.SetBlendShapeWeight(1, 100);
            }
            Assert.AreEqual(.001f, Bake(patch)[0].z - Bake(body)[0].z, .00001f);
            if (!gated)
            {
                var bindings = clip.GetFloatCurveBindings().Where(b =>
                    b.propertyName.StartsWith("blendShape.__MFD_", StringComparison.Ordinal)).ToArray();
                CollectionAssert.AreEquivalent(new[] { "Body", "Patch" }, bindings.Select(b => b.path));
                Assert.AreEqual(clip.GetFloatCurve(bindings[0]).Evaluate(.5f),
                                clip.GetFloatCurve(bindings[1]).Evaluate(.5f), .00001f);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FollowerReusesLowerOrderTermsWhenASwitchedPressurePoseIsSkipped(bool layered)
        {
            var body = Clothing(0);
            body.name = "Body";
            var patch = Clothing(.0005f);
            patch.name = "Patch";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            var c = Contact(body, a, b);
            c.CorrectionToleranceMm = 0;
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            if (layered)
                Interleave(c, .5f, Clothing(.0001f));
            a.sharedMesh.AddBlendShapeFrame("Pressure", 100,
                Enumerable.Repeat(Vector3.back * .003f, 3).ToArray(), null, null);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("A", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 0, 1, 1));
            clip.SetFloatCurve("B", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            clip.SetFloatCurve("A", typeof(SMR), "blendShape.Pressure", AnimationCurve.Linear(0, 0, 1, 100));
            var batch = Solve(c, services);
            Assert.GreaterOrEqual(batch.ReusedSolves, 1);
            Assert.GreaterOrEqual(body.sharedMesh.blendShapeCount, 3);
            Assert.AreEqual(body.sharedMesh.blendShapeCount, patch.sharedMesh.blendShapeCount);
            for (int i = 0; i < body.sharedMesh.blendShapeCount; i++)
            {
                int k = patch.sharedMesh.GetBlendShapeIndex(body.sharedMesh.GetBlendShapeName(i));
                Assert.GreaterOrEqual(k, 0);
                var movement = new Vector3[3];
                var follower = new Vector3[3];
                body.sharedMesh.GetBlendShapeFrameVertices(i, 0, movement, null, null);
                patch.sharedMesh.GetBlendShapeFrameVertices(k, 0, follower, null, null);
                for (int j = 0; j < 3; j++)
                    AssertVector(movement[j], follower[j]);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FollowerUsesSharedBonesOnlyWhenSkinAdaptationIsEnabled(bool enabled)
        {
            var body = Clothing(0);
            var patch = Clothing(.001f);
            var outer = Clothing(-.002f);
            var a = body.bones[0];
            var b = outer.bones[0];
            SkinPanel(body, a, b, .1f);
            SkinPanel(patch, a, b, .4f, reversed: true);
            var c = Contact(body, outer);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            c.AdaptSkinWeights = enabled;
            Solve(c);
            b.localPosition = .01f * Vector3.forward;
            Assert.AreEqual(enabled ? .001f : .004f, Bake(patch)[0].z - Bake(body)[0].z, .00002f);
        }

        [Test]
        public void FollowerSeesTheFinalPressureOnAnIntermediateLayerAndTheOuterFit()
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var coat = Clothing(.001f);
            var seam = Clothing(.0009f);
            var patch = Clothing(.002f);
            var c = Contact(body, coat);
            c.AdaptSkinWeights = false;
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.BaseSoftness = 1;
            c.CompressionMm = 2;
            var layer = Interleave(c, .5f, lining);
            layer.ApplyPressure = true;
            layer.MeshSettings.Add(FollowSurface(lining, seam));
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = coat, SurfaceFollowers = { patch } });
            Solve(c);
            Assert.Less(Bake(lining)[0].z, .00049f);
            Assert.Less(Bake(coat)[0].z, .00099f);
            Assert.AreEqual(.0004f, Bake(seam)[0].z - Bake(lining)[0].z, .00001f);
            Assert.AreEqual(.001f, Bake(patch)[0].z - Bake(coat)[0].z, .00001f);
        }

        [Test]
        public void FollowerDependenciesRespectOrderingAndRejectAmbiguousSources()
        {
            var body = Clothing(0);
            var patch = Clothing(.0003f);
            var a = Contact(body, Clothing(-.001f));
            var b = Contact(body, Clothing(-.002f));
            var usePatch = Contact(patch, Clothing(-.003f));
            a.InnerMeshSettings.Add(FollowSurface(body, patch));
            b.InnerMeshSettings.Add(FollowSurface(body, patch));
            Assert.AreEqual(1, ContactGroup.Collect(new[] { a, b }).Single().FollowerSources.Count);
            Assert.AreEqual(3, ContactGroup.Collect(new[] { a, usePatch, b }).Count);
            a.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = a.OuterMeshes[0], SurfaceFollowers = { patch } });
            Assert.Throws<InvalidOperationException>(() => new ContactBatch(a, root.transform, 0));
            a.OuterMeshWeights.Clear();
            a.InnerMeshSettings[0].SurfaceFollowers.Add(body);
            Assert.Throws<InvalidOperationException>(() => new ContactBatch(a, root.transform, 0));
        }

        [Test]
        public void FollowersRespectDisabledProxiesEditorOnlyAndUpstreamReplacements()
        {
            var body = Clothing(0);
            var outfit = Clothing(-.002f);
            var patch = Clothing(.0005f);
            patch.tag = "EditorOnly";
            var c = Contact(body, outfit);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            Assert.AreEqual(2, new ContactBatch(c, root.transform, 0).Outputs.Count);
            var map = new[] { body, outfit, patch }.ToDictionary(x => x, ContactProxy);
            var proxy = map[patch];
            proxy.sharedMesh = Clothing(.001f).sharedMesh;
            proxy.enabled = false;
            Assert.AreEqual(2, new ContactBatch(c, root.transform, 0, null, map).Outputs.Count);
            proxy.enabled = true;
            var batch = new ContactBatch(c, root.transform, 0, null, map, ComputeContext.NullContext);
            try
            {
                batch.Run();
                Assert.AreEqual(.001f, Bake(proxy)[0].z - Bake(map[body])[0].z, .00001f);
                Assert.AreEqual(.0005f, Bake(patch)[0].z, .00001f);
            }
            finally
            {
                foreach (var o in batch.Outputs)
                    o.Restore();
            }
        }

        [Test]
        public void FollowerDraftTracksPressureAndWeightWithoutDrift()
        {
            var body = Clothing(0);
            var coat = Clothing(.0005f);
            var patch = Clothing(.001f);
            var trim = Clothing(.002f);
            var c = Contact(body, coat);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = coat, SurfaceFollowers = { trim } });
            c.CompressionMm = 2;
            c.BaseSoftness = 1;
            c.FitStrength = 1;
            c.PullOuterMeshIn = true;
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                var source = batch.Outputs.Single(o => o.Original == body);
                var follower = batch.Outputs.Single(o => o.Original == patch);
                var garment = batch.Outputs.Single(o => o.Original == coat);
                var detail = batch.Outputs.Single(o => o.Original == trim);
                var first = new ContactDragPreview.Values(c) { Inner = -3 };
                ContactDragPreview.Show(c, first);
                Assert.AreEqual(.001f, follower.Draft.vertices[0].z - source.Draft.vertices[0].z, .00001f);
                var points = follower.Draft.vertices;
                ContactDragPreview.ShowWeight(c, coat, .5f);
                Assert.AreEqual(.0015f, detail.Draft.vertices[0].z - garment.Draft.vertices[0].z, .00001f);
                ContactDragPreview.Show(c, first);
                CollectionAssert.AreEqual(points, follower.Draft.vertices);
                ContactDragPreview.End(c);
                Assert.IsNull(follower.Draft);
                Assert.IsNull(detail.Draft);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void FollowerDraftSurvivesPreviewProxyReplacement()
        {
            root.AddComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
            var body = Clothing(0);
            var coat = Clothing(.0005f);
            var patch = Clothing(.001f);
            var c = Contact(body, coat);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.BaseSoftness = 1;
            c.CompressionMm = 2;
            var originals = new[] { body, coat, patch };
            var group = RenderGroup.For(originals).WithData(new[] { c }, (a, b) => a.SequenceEqual(b));
            var proxies = originals.Select(r => ((Renderer)r, (Renderer)ContactProxy(r))).ToArray();
            var filter = new ContactPreviewFilter();
            var node = filter.Instantiate(group, proxies, ComputeContext.NullContext).GetAwaiter().GetResult();
            IRenderFilterNode refreshed = null;
            try
            {
                var next = originals.Select(r => ((Renderer)r, (Renderer)ContactProxy(r))).ToArray();
                refreshed = node.Refresh(next, new ComputeContext("Follower proxy"), RenderAspects.Everything)
                                .GetAwaiter().GetResult();
                Assert.IsNotNull(refreshed);
                node.Dispose();
                node = null;
                foreach (var pair in proxies)
                    UnityEngine.Object.DestroyImmediate(pair.Item2.gameObject);
                var target = (SMR)next[2].Item2;
                refreshed.OnFrame(patch, target);
                var exact = target.sharedMesh;
                ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { Inner = -3 });
                refreshed.OnFrame(patch, target);
                Assert.AreNotSame(exact, target.sharedMesh);
                Assert.AreNotEqual(exact.vertices[0].z, target.sharedMesh.vertices[0].z);
                ContactDragPreview.End(c);
                refreshed.OnFrame(patch, target);
                Assert.AreSame(exact, target.sharedMesh);
            }
            finally
            {
                node?.Dispose();
                refreshed?.Dispose();
            }
        }

        [Test]
        public void AddingRendererSettingsDoesNotCopyThePreviousFollowerList()
        {
            var body = Clothing(0);
            var a = Clothing(.001f);
            var b = Clothing(.002f);
            var patch = Clothing(.003f);
            var c = Contact(body, a, b);
            c.InnerMeshSettings.Add(FollowSurface(body, patch));
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = a, SurfaceFollowers = { Clothing(.004f) } });
            using var data = new SerializedObject(c);
            LayerMeshControl.Set(data.FindProperty(nameof(c.InnerMeshSettings)), Clothing(0), false, false, 1);
            MeshResponseControl.SetWeight(data.FindProperty(nameof(c.OuterMeshWeights)), b, .3f);
            data.ApplyModifiedPropertiesWithoutUndo();
            Assert.IsEmpty(c.InnerMeshSettings[1].SurfaceFollowers);
            Assert.IsEmpty(c.OuterMeshWeights[1].SurfaceFollowers);
            Assert.AreSame(patch, c.InnerMeshSettings[0].SurfaceFollowers.Single());
        }
    }
}
