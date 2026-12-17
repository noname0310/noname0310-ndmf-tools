using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private ContactDeformation Contact(SMR body, params SMR[] clothing)
        {
            var c = root.AddComponent<ContactDeformation>();
            c.InnerMeshes = new List<SMR> { body };
            c.OuterMeshes = clothing.ToList();
            c.AdaptiveTessellation = false;
            c.SubdivisionLevels = 1;
            c.PullOuterMeshIn = false;
            c.CompressionMm = 0;
            c.VolumeRecovery = 0;
            return c;
        }

        private ContactBatch Solve(ContactDeformation settings, AnimatorServicesContext animator = null)
        {
            var batch = new ContactBatch(settings, root.transform, 0, animator);
            batch.Run();
            foreach (var o in batch.Outputs)
                if (o.Result != null)
                    ownedMeshes.Add(o.Result);
            return batch;
        }

        [TestCase(40f)]
        [TestCase(25f, 100f)]
        [TestCase(10f, 40f, 80f)]
        [TestCase(25f, 100f, 150f)]
        [TestCase(-25f)]
        [TestCase(-60f, -25f)]
        [TestCase(-25f, 80f)]
        [TestCase(-40f, 0f, 100f)]
        public void ShapePoseMatchesBakeMeshInsideAndOutsideAuthoredFrames(params float[] frames)
        {
            var body = Clothing(0);
            var mesh = body.sharedMesh;
            mesh.tangents = Enumerable.Repeat(new Vector4(1, 0, 0, -1), 3).ToArray();
            for (int i = 0; i < frames.Length; i++)
            {
                // Independent axes expose any contribution from an adjacent frame.
                var delta = new Vector3[3];
                delta[0][i] = .1f;
                mesh.AddBlendShapeFrame("Pulse", frames[i], delta, delta, delta);
            }

            var baked = new Mesh();
            ownedMeshes.Add(baked);
            foreach (float weight in new[] { -75f, -40f, -10f, 0f, 12f, 25f, 40f, 75f, 80f, 100f, 130f, 180f })
            {
                body.SetBlendShapeWeight(0, weight);
                body.BakeMesh(baked, true);
                var p = mesh.vertices;
                var n = mesh.normals;
                var t = mesh.tangents;
                SkinnedSurface.ApplyShapePose(mesh, new[] { weight }, ref p, ref n, ref t);
                AssertVector(baked.vertices[0], p[0]);
                AssertVector(baked.normals[0], n[0]);
                AssertVector(baked.tangents[0], t[0]);
                Assert.AreEqual(baked.tangents[0].w, t[0].w);
            }
        }

        [Test]
        public void ReversedShapeIncludesClampBoundariesOnlyWhenTheyBendTheCurve()
        {
            var shell = Clothing(0);
            shell.sharedMesh.AddBlendShapeFrame("Fit", 40, new Vector3[3], null, null);
            var signal = new ContactAnimation.Signal { Start = 0 };
            signal.Outputs.Add((shell, 0, 80, -2));
            var knots = ContactAnimation.SampleKnots(signal, 50, 1);
            CollectionAssert.AreEqual(PlayerSettings.legacyClampBlendShapeWeights
                ? new float[] { 0, 20, 40, 50 } : new float[] { 0, 50 }, knots);
        }

        [Test]
        public void ContactCorrectionFollowsTheLastFrameThroughTheEndOfTheClip()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var shell = Clothing(.0005f);
            shell.name = "Outer";
            shell.sharedMesh.AddBlendShapeFrame("Fit", 40, Enumerable.Repeat(.002f * Vector3.back, 3).ToArray(), null, null);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Outer", typeof(SMR), "blendShape.Fit", AnimationCurve.Linear(0, 0, 1, 100));
            var batch = Solve(Contact(body, shell), services);
            Assert.AreEqual(1, batch.Shapes);
            Assert.AreEqual(PlayerSettings.legacyClampBlendShapeWeights ? 2 : 1, batch.ShapeFrames);
            foreach (float w in new[] { 20f, 40f, 70f, 100f })
            {
                shell.SetBlendShapeWeight(0, w);
                body.SetBlendShapeWeight(0, w);
                Assert.That(Bake(shell)[0].z - Bake(body)[0].z, Is.EqualTo(.0005f).Within(.00001f), $"At {w}");
            }
        }

        [Test]
        public void ExtrapolatedPoseDoesNotFalselyCollapseAContactFace()
        {
            var body = Renderer("Surface", new[] { Vector3.zero, Vector3.right, Vector3.up });
            var mesh = body.sharedMesh;
            mesh.AddBlendShapeFrame("Pulse", 25, new[] { Vector3.zero, Vector3.zero, Vector3.up }, null, null);
            mesh.AddBlendShapeFrame("Pulse", 100, new[] { Vector3.zero, Vector3.zero, Vector3.down * .5f }, null, null);
            body.SetBlendShapeWeight(0, 130);
            Assert.Greater(Bake(body)[2].y, .2f);
            Assert.IsTrue(new SurfaceGraph(body, true).HasSurface);
        }

        [Test]
        public void FaceInteriorContactMovesAnEnclosingFaceWithoutAnyVertexHit()
        {
            var body = Body();
            var outer = Clothing(-.001f);
            var source = body.sharedMesh;
            var settings = Contact(body, outer);
            var batch = Solve(settings);
            Assert.AreNotSame(source, body.sharedMesh);
            Assert.That(source.vertices.All(v => v.z == 0));
            Assert.Less(batch.MaxResidual, .00001f);
            Assert.Less(body.sharedMesh.vertices.Average(v => v.z), -.001f);
            Assert.AreEqual(0, batch.Shapes);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PinAndOutOfRangeGarmentsLeaveOriginalGeometryUntouched(bool pin)
        {
            var body = Clothing(0);
            var outer = Clothing(pin ? -.001f : .1f);
            var original = body.sharedMesh;
            var settings = Contact(body, outer);
            if (pin)
                settings.Masks.Add(new ContactRegion { Renderer = body, Control = ContactControl.Pin,
                                                       Center = root.transform, Size = Vector3.one });
            var batch = Solve(settings);
            Assert.AreSame(original, body.sharedMesh);
            Assert.AreEqual(pin, batch.MaxResidual > 0);
        }

        [Test]
        public void AnExactHitOnOneInnerSurfaceCannotBeReplacedByADistantLayer()
        {
            var body = Clothing(0);
            var other = Clothing(-.03f);
            var shell = Clothing(0);
            var c = Contact(body, shell);
            c.InnerMeshes.Add(other);
            c.PullOuterMeshIn = true;
            var source = shell.sharedMesh;
            Solve(c);
            Assert.AreSame(source, shell.sharedMesh);
        }

        [Test]
        public void InactiveLayersAreNotBakedIntoTheBody()
        {
            var body = Clothing(0);
            var outer = Clothing(-.001f);
            outer.enabled = false;
            var c = Contact(body, outer);
            Assert.AreEqual(0, Solve(c).Poses);
            c.SyncVisibility = false;
            Assert.AreEqual(1, Solve(c).Poses);
            Assert.Less(body.sharedMesh.vertices[0].z, -.001f);
        }

        [Test]
        public void ManualLoopSelectionSurvivesAnUpstreamNormalOffset()
        {
            var body = Body();
            var clothing = Clothing(.002f);
            var mesh = clothing.sharedMesh;
            var c = Contact(body, clothing);
            c.BoundarySelection = ContactEdgeMode.SelectedLoops;
            c.SelectedLoops.Add(new ContactEdge
            {
                Renderer = clothing, Vertex = 0, LocalPoint = mesh.vertices[0],
                Topology = EdgeInfluence.Topology(mesh.vertexCount, mesh.triangles)
            });
            var offset = Generate(clothing, body, .002f);
            offset.Apply();
            var surface = new ContactSurface(new SurfaceGraph(clothing), clothing, null, c, false, null);
            EdgeInfluence.Apply(surface, new EdgeProfile(1, 5, c.EdgeProfile, c.BoundarySelection, c.SelectedLoops));
            Assert.That(surface.Edge, Is.All.EqualTo(1));
        }

        [Test]
        public void EdgeOffsetsWorkWithoutBaseOffsetAndRespectMasksAndBoneExclusion()
        {
            var clothing = Clothing(.003f);
            var body = Body();
            var option = clothing.gameObject.AddComponent<NormalFieldOffset>();
            option.TargetBody = body;
            option.Offset = 0;
            option.OffsetEdges = true;
            option.ExtraEdgeOffset = -.002f;
            option.CustomDistanceFalloff = true;
            option.DistanceProfile = AnimationCurve.Constant(0, 1, .5f);
            option.LimitToBones.Add(new BoneInfluence { Bone = clothing.rootBone });
            var center = new GameObject("Anchor").transform;
            center.SetParent(root.transform, false);
            center.position = clothing.sharedMesh.vertices[0];
            option.Masks.Add(
                new ContactRegion { Control = ContactControl.Pin, Center = center, Size = Vector3.one * .01f });
            var request = new OffsetRequest(clothing, body, 0, .01f, option);
            var result = NormalFieldProcessor.Generate(new[] { request }).Single();
            ownedMeshes.Add(result.Mesh);
            Assert.That(result.Mesh.vertices[0].z, Is.EqualTo(.003f).Within(1e-6));
            Assert.That(result.Mesh.vertices[1].z, Is.EqualTo(.002f).Within(1e-6));
            option.ProtectBones.Add(new BoneInfluence { Bone = clothing.rootBone });
            var pinned = NormalFieldProcessor.Generate(new[] { request }).Single();
            ownedMeshes.Add(pinned.Mesh);
            Assert.That(pinned.MovedVertices, Is.Zero);
        }

        [TestCase(ContactRegionShape.Box)]
        [TestCase(ContactRegionShape.Sphere)]
        [TestCase(ContactRegionShape.Capsule)]
        public void MaskGuideAndWeightShareLocalDimensions(ContactRegionShape shape)
        {
            var center = new GameObject("Mask").transform;
            center.SetParent(root.transform, false);
            center.localPosition = new Vector3(.3f, .1f, -.1f);
            center.localRotation = Quaternion.Euler(20, -35, 50);
            center.localScale = new Vector3(.4f, 2, .55f);
            var mask = new ContactRegion { Shape = shape, Center = center, Size = new Vector3(.1f, .3f, .2f),
                                           FeatherMm = 10 };
            var volume = new ContactVolume(mask);
            Assert.AreEqual(.01f, volume.Feather, 1e-6);
            var normal = new Vector3(1, 1, 1).normalized;
            var boundary = shape == ContactRegionShape.Box ? new Vector3(.05f, .15f, .1f)
                             : normal * .05f + (shape == ContactRegionShape.Sphere ? Vector3.zero : Vector3.up * .1f);
            // Check an actual converted vertex at the midpoint of the feather band.
            var point = center.TransformPoint(boundary + normal * .005f);
            var r = Renderer("Masked", new[] { point, point + Vector3.right, point + Vector3.up });
            var opt = Contact(r, Clothing());
            mask.Control = ContactControl.Pin;
            opt.Masks.Add(mask);
            var surface = new ContactSurface(new SurfaceGraph(r), r, null, opt, false, null);
            Assert.AreEqual(.5f, surface.Pin[0], .0001f);
            Assert.AreEqual(1f, volume.Weight(boundary), .0001f);
            Assert.AreEqual(0f, volume.Weight(boundary + normal * volume.Feather), .0001f);
        }

        [Test]
        public void MaskGuideFollowsOwnerAndCenterOnly()
        {
            var center = Clothing().transform;
            var region = new ContactRegion { Center = center, Shape = ContactRegionShape.Capsule, Invert = true };
            Assert.IsTrue(ContactRegionGizmos.Visible(region, true, root.transform));
            Assert.IsTrue(ContactRegionGizmos.Visible(region, false, center));
            Assert.IsFalse(ContactRegionGizmos.Visible(region, false, root.transform));
            Assert.AreEqual(0f, new ContactVolume(region).HalfSegment);
            region.Shape = ContactRegionShape.Texture;
            Assert.IsFalse(ContactRegionGizmos.Visible(region, true, center));
            region.Shape = ContactRegionShape.Box;
            region.Center = null;
            Assert.IsFalse(ContactRegionGizmos.Visible(region, true, root.transform));
        }

        [Test]
        public void TextureStrengthAndPinUseTheAssignedSlot()
        {
            var clothing = Clothing(.001f);
            var body = Body();
            var texture = new Texture2D(2, 1, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp };
            try
            {
                texture.SetPixels(new[] { Color.black, Color.white });
                texture.Apply();
                clothing.sharedMesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.right };
                var c = clothing.gameObject.AddComponent<NormalFieldOffset>();
                c.Masks.Add(new ContactRegion { Shape = ContactRegionShape.Texture, Mask = texture,
                                                Control = ContactControl.Pull, Value = 0 });
                var result =
                    NormalFieldProcessor.Generate(new[] { new OffsetRequest(clothing, body, .001f, 0, c) }).Single();
                ownedMeshes.Add(result.Mesh);
                Assert.That(result.Mesh.vertices[0].z, Is.EqualTo(.002f).Within(1e-6));
                Assert.That(result.Mesh.vertices[1].z, Is.EqualTo(.001f).Within(1e-6));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void SubdivisionHonorsBudgetAcrossASeamAndPreservesFramesAndSkin()
        {
            var r = Renderer("Patch", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.up, Vector3.right,
                                              new Vector3(1, 1, 0) });
            var m = r.sharedMesh;
            m.subMeshCount = 2;
            m.SetTriangles(new[] { 0, 1, 2 }, 0);
            m.SetTriangles(new[] { 3, 4, 5 }, 1);
            m.uv = new[] { Vector2.zero, Vector2.zero, Vector2.zero, Vector2.one, Vector2.one, Vector2.one };
            foreach (float w in new[] { 50f, 100f })
                m.AddBlendShapeFrame("Adjust", w, Enumerable.Repeat(Vector3.forward * w * .001f, 6).ToArray(), null,
                                     null);
            var g = new SurfaceGraph(r);
            var split = new AdaptiveSubdivision(g);
            split.Select(g, new[] { 0 }, 1.1f);
            int budget = 1;
            Assert.IsNull(split.Build(ref budget));
            budget = 2;
            var output = split.Build(ref budget);
            ownedMeshes.Add(output);
            Assert.AreEqual(0, budget);
            Assert.AreEqual(8, output.vertexCount);
            Assert.AreEqual(6, output.GetTriangles(1).Length);
            Assert.AreEqual(6, output.GetTriangles(0).Length);
            AssertVector(output.vertices[6], output.vertices[7]);
            Assert.AreNotEqual(output.uv[6], output.uv[7]);
            Assert.AreEqual(1, output.boneWeights[7].weight0);
            Assert.AreEqual(2, output.GetBlendShapeFrameCount(0));
            var dv = new Vector3[8];
            output.GetBlendShapeFrameVertices(0, 1, dv, null, null);
            AssertVector(.1f * Vector3.forward, dv[7]);
        }

        [Test]
        public void DifferentSwitchesGenerateJointCorrectionWithoutDoublingTheDisplacement()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            var c = Contact(body, a, b);
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("A", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            clip.SetFloatCurve("B", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 1, 1, 0));
            var result = Solve(c, services);
            Assert.AreEqual(3, result.Shapes);
            Assert.AreEqual(2, controller.Parameters.Count);
            Assert.That(Bake(body)[0].z, Is.EqualTo(-.0025f).Within(1e-5));
            body.SetBlendShapeWeight(1, 0);
            body.SetBlendShapeWeight(2, 0);
            Assert.That(Bake(body)[0].z, Is.EqualTo(-.0015f).Within(1e-5));
        }

        private (AnimatorServicesContext services, VirtualAnimatorController controller, VirtualClip clip) VirtualFX()
        {
            var animator = root.AddComponent<Animator>();
            var build = new BuildContext(root, null);
            var services = build.ActivateExtensionContextRecursive<AnimatorServicesContext>();
            var ctx = services.ControllerContext;
            var controller = VirtualAnimatorController.Create(ctx.CloneContext, "Fixture");
            ctx.Controllers[animator] = controller;
            var layer = controller.AddLayer(LayerPriority.Default, "Outfit");
            var clip = VirtualClip.Create("Toggle");
            layer.StateMachine.DefaultState = layer.StateMachine.AddState("Change", clip);
            return (services, controller, clip);
        }

        [Test]
        public void InteriorCurveMaximumAndReverseChannelsAreSampled()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var garment = Clothing(.0005f);
            garment.name = "Outer";
            var delta = Enumerable.Repeat(Vector3.forward * .003f, 3).ToArray();
            body.sharedMesh.AddBlendShapeFrame("A", 100, delta, null, null);
            body.sharedMesh.AddBlendShapeFrame("B", 100, delta, null, null);
            body.SetBlendShapeWeight(1, 100);
            var c = Contact(body, garment);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Inner", typeof(SMR), "blendShape.A",
                               new AnimationCurve(new Keyframe(0, 0, 0, 400), new Keyframe(1, 0, -400, 0)));
            clip.SetFloatCurve("Inner", typeof(SMR), "blendShape.B",
                               new AnimationCurve(new Keyframe(0, 100, 0, -400), new Keyframe(1, 100, 400, 0)));
            var motion = new ContactAnimation(c, root.transform, new[] { body }, new[] { garment }, services);
            Assert.AreEqual(2, motion.Poses.Count);
            var pose = motion.Poses[1];
            pose.Apply();
            Assert.AreEqual(100, body.GetBlendShapeWeight(0));
            Assert.AreEqual(0, body.GetBlendShapeWeight(1));
            pose.Reset();
            Assert.AreEqual(100, body.GetBlendShapeWeight(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BuildSamplesLinkedShapesAndGeneratesOnlyNecessarySwitches(bool gated)
        {
            var body = Clothing(0);
            body.name = "Inner";
            var garment = Clothing(.0005f);
            garment.name = "Outer";
            body.sharedMesh.AddBlendShapeFrame("Size", 100, Enumerable.Repeat(Vector3.forward * .003f, 3).ToArray(),
                                               null, null);
            garment.sharedMesh.AddBlendShapeFrame("Fit", 100, Enumerable.Repeat(Vector3.forward * .001f, 3).ToArray(),
                                                  null, null);
            var c = Contact(body, garment);
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Inner", typeof(SMR), "blendShape.Size", AnimationCurve.Linear(0, 0, 1, 100));
            clip.SetFloatCurve("Outer", typeof(SMR), "blendShape.Fit", AnimationCurve.Linear(0, 0, 1, 50));
            if (gated)
                clip.SetFloatCurve("Outer", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            var solved = Solve(c, services);
            Assert.AreEqual(2, solved.Poses, "Proportional inputs should share a sample.");
            Assert.AreEqual(1, solved.Shapes);
            Assert.AreEqual(0, body.GetBlendShapeWeight(0));
            Assert.AreEqual(0, garment.GetBlendShapeWeight(0));
            var delta = new Vector3[3];
            body.sharedMesh.GetBlendShapeFrameVertices(1, 0, delta, null, null);
            Assert.That(delta[0].z, Is.EqualTo(-.0025f).Within(1e-5));
            if (gated)
            {
                Assert.AreEqual(2, controller.Parameters.Count);
                Assert.AreEqual(2, controller.Layers.Count());
                Assert.IsTrue(controller.AllReachableNodes().OfType<VirtualBlendTree>().Any());
            }
            else
            {
                Assert.AreEqual(1, controller.Layers.Count());
                Assert.IsEmpty(controller.Parameters);
                var binding = clip.GetFloatCurveBindings().Single(
                    b => b.propertyName.StartsWith("blendShape.__MFD_", StringComparison.Ordinal));
                Assert.That(clip.GetFloatCurve(binding).Evaluate(.5f), Is.EqualTo(50).Within(.0001));
            }
        }

        [Test]
        public void MatchingSwitchesShareAGroupAndAConstantSwitchRequiresNoLayer()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            var c = Contact(body, a, b);
            var (services, controller, clip) = VirtualFX();
            foreach (var r in new[] { a, b })
                clip.SetFloatCurve(r.name, typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            clip.SetFloatCurve("A", typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 1));
            var one = Solve(c, services);
            Assert.AreEqual(1, one.Shapes);
            Assert.AreEqual(1, controller.Parameters.Count);
            Assert.AreEqual(100, body.GetBlendShapeWeight(0));
            Assert.That(Bake(body)[0].z, Is.EqualTo(-.0025f).Within(1e-5));
        }
    }
}
