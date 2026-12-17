using System;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
#if MFD_MA
using nadena.dev.modular_avatar.core;
#endif

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private ContactTopology Prepare(ContactDeformation settings)
        {
            var plan = new ContactTopology(settings, root.transform);
            plan.CaptureCuts(root.transform, settings);
            var batch = new ContactBatch(settings, root.transform, 0);
            batch.Prepare(plan);
            foreach (var o in batch.Outputs)
                if (o.Result != null)
                    ownedMeshes.Add(o.Result);
            return plan;
        }

        private ContactBatch Finish(ContactDeformation settings, ContactTopology plan,
                                    nadena.dev.ndmf.animator.AnimatorServicesContext services = null)
        {
            var batch = new ContactBatch(settings, root.transform, 0, services) { Prepared = plan };
            batch.Run();
            foreach (var o in batch.Outputs)
                if (o.Result != null)
                    ownedMeshes.Add(o.Result);
            return batch;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EmptySlotsDoNotAbortOtherSurfaces(bool compact)
        {
            var body = Clothing(0);
            var deleted = Clothing(-.01f);
            var garment = Clothing(-.001f);
            if (compact)
            {
                var m = deleted.sharedMesh;
                m.Clear();
                m.vertices = new[] { Vector3.zero };
                m.normals = new[] { Vector3.forward };
                m.bindposes = new[] { Matrix4x4.identity };
                m.boneWeights = new[] { new BoneWeight { weight0 = 1 } };
                m.triangles = new[] { 0, 0, 0 };
            }
            else
                deleted.sharedMesh.triangles = new[] { 0, 0, 0 };
            var original = body.sharedMesh;
            var c = Contact(body, deleted);
            c.AdaptiveTessellation = true;
            Finish(c, Prepare(c));
            Assert.AreSame(original, body.sharedMesh);
            c.OuterMeshes.Add(garment);
            var inner = Clothing(0);
            inner.sharedMesh.triangles = new[] { 0, 0, 0 };
            var retained = inner.sharedMesh;
            c.InnerMeshes.Add(inner);
            Finish(c, Prepare(c));
            Assert.AreSame(retained, inner.sharedMesh);
            Assert.That(body.sharedMesh.vertices[0].z, Is.EqualTo(-.0015f).Within(1e-5));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void CorrectiveFramesStayOffTheSamplingMeshUntilCommit(bool subdivided, bool abort)
        {
            var body = Clothing(0);
            var source = body.sharedMesh;
            source.AddBlendShapeFrame("Authored", 100, new[] { Vector3.zero, Vector3.left, Vector3.zero }, null, null);
            body.SetBlendShapeWeight(0, 10);
            var output = new SurfaceOutput(body, body);
            if (subdivided)
                output.Replace(UnityEngine.Object.Instantiate(source));
            var input = body.sharedMesh;
            var shift = Enumerable.Repeat(.001f * Vector3.up, 3).ToArray();
            try
            {
                body.SetBlendShapeWeight(0, 75);
                var before = Bake(body);
                Assert.IsTrue(output.Write(shift, "First"));
                Assert.IsTrue(output.Write(shift, "Second"));
                Assert.AreSame(input, body.sharedMesh);
                Assert.AreEqual(1, input.blendShapeCount);
                Assert.AreEqual(75, body.GetBlendShapeWeight(0));
                CollectionAssert.AreEqual(before, Bake(body));
                if (!abort)
                {
                    output.Finish();
                    Assert.AreSame(output.Result, body.sharedMesh);
                    Assert.AreEqual(3, body.sharedMesh.blendShapeCount);
                    Assert.AreEqual(10, body.GetBlendShapeWeight(0));
                    Assert.IsTrue(!subdivided || input == null);
                }
            }
            finally
            {
                output.Restore();
            }
            Assert.IsTrue(!subdivided || input == null);
            Assert.AreSame(source, body.sharedMesh);
            Assert.AreEqual(1, source.blendShapeCount);
            Assert.AreEqual(10, body.GetBlendShapeWeight(0));
        }

        [Test]
        public void HiddenSectionUsesVisibleSkinningAndKeepsItsSwitch()
        {
            var body = Clothing(0);
            var shell = Clothing(-.001f);
            var control = Clothing(0);
            var proxy = new GameObject("Visibility").transform;
            proxy.SetParent(body.rootBone, false);
            body.bones = new[] { proxy, body.rootBone };
            var mesh = body.sharedMesh;
            mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            mesh.boneWeights = mesh.vertices.Select((_, i) => new BoneWeight
            {
                boneIndex0 = 0, weight0 = i == 0 ? 1 : .75f, boneIndex1 = 1, weight1 = i == 0 ? 0 : .25f
            }).ToArray();
            var before = body.bones;
            var weights = mesh.boneWeights;
            var c = Contact(body, shell);
            c.InnerMeshes.Add(control);
            SampleScale(proxy, Vector3.one * float.NaN);
            Assert.IsTrue(float.IsNaN(proxy.localScale.x));
            Solve(c);
            Assert.AreEqual(before, body.bones);
            Assert.IsTrue(float.IsNaN(proxy.localScale.x));
            CollectionAssert.AreEqual(weights, body.sharedMesh.boneWeights);
            // Deliberately bake the restored NaN switch. Unity reports the
            // invalid bounds before returning the hidden vertices.
            LogAssert.Expect(LogType.Assert, "Invalid AABB result");
            Assert.IsTrue(Bake(body).All(v => !SurfaceNormalField.Finite(v)));
            proxy.localScale = Vector3.one;
            var actual = Bake(body);
            var expected = Bake(control);
            Assert.Less(expected[0].z, -.001f);
            for (int i = 0; i < expected.Length; i++)
                Assert.Less(Vector3.Distance(expected[i], actual[i]), 1e-6f);
        }

        [Test]
        public void InvalidSkinningIsStillReportedAndOtherVisibilityBindingsAreRestored()
        {
            var body = Clothing(0);
            var shell = Clothing(-.001f);
            shell.name = "Outer";
            var switchBone = new GameObject("Visibility").transform;
            switchBone.SetParent(body.rootBone, false);
            body.bones = new[] { switchBone };
            SampleScale(switchBone, Vector3.one * float.NaN);
            var invalid = new GameObject("Invalid").transform;
            invalid.SetParent(shell.rootBone, false);
            shell.bones = new[] { invalid };
            SampleScale(invalid, new Vector3(float.NaN, 1, 1));
            // The palette check must reject this before BakeMesh computes bounds.
            var error = Assert.Throws<InvalidOperationException>(() => Solve(Contact(body, shell)));
            StringAssert.Contains("non-finite", error.Message);
            StringAssert.Contains(invalid.name, error.Message);
            StringAssert.Contains(shell.name, error.Message);
            Assert.AreSame(switchBone, body.bones[0]);
            Assert.IsTrue(float.IsNaN(switchBone.localScale.x));
        }

        [Test]
        public void AnEmptyContactSetupDoesNotSampleTheInnerSkin()
        {
            var body = Clothing(0);
            var bone = new GameObject("Invalid").transform;
            bone.SetParent(body.rootBone, false);
            body.bones = new[] { bone };
            SampleScale(bone, new Vector3(float.NaN, 1, 1));
            var source = body.sharedMesh;
            Solve(Contact(body));
            Assert.AreSame(source, body.sharedMesh);
            Assert.AreSame(bone, body.bones[0]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnusedNonFiniteBonesDoNotBlockContact(bool outsideInfluenceLimit)
        {
            var body = Clothing(0);
            var shell = Clothing(-.001f);
            var unused = new GameObject("Unused").transform;
            unused.SetParent(body.rootBone, false);
            body.bones = new[] { body.rootBone, unused };
            body.sharedMesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            if (outsideInfluenceLimit)
            {
                body.quality = SkinQuality.Bone1;
                body.sharedMesh.boneWeights = Enumerable.Repeat(new BoneWeight
                {
                    boneIndex0 = 0, weight0 = .75f, boneIndex1 = 1, weight1 = .25f
                }, 3).ToArray();
            }
            SampleScale(unused, new Vector3(float.NaN, 1, 1));
            Solve(Contact(body, shell));
            Assert.AreSame(unused, body.bones[1]);
            Assert.IsTrue(float.IsNaN(unused.localScale.x));
            unused.localScale = Vector3.one;
            Assert.That(Bake(body)[0].z, Is.EqualTo(-.0015f).Within(1e-5));
        }

        private void SampleScale(Transform bone, Vector3 value)
        {
            var clip = new AnimationClip();
            try
            {
                string path = UnityEditor.AnimationUtility.CalculateTransformPath(bone, root.transform);
                for (int axis = 0; axis < 3; axis++)
                {
                    // The bulk key constructor drops NaN keys. Evaluate the same
                    // single-key scale switch that a generated clip would use.
                    var curve = new AnimationCurve();
                    curve.AddKey(new Keyframe(0, value[axis]));
                    clip.SetCurve(path, typeof(Transform), "m_LocalScale." + "xyz"[axis], curve);
                }
                clip.SampleAnimation(root, 0);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void CollapsedAccessoryOutsideThePatchDoesNotNeedAnInverse()
        {
            var vertices = Clothing(0).sharedMesh.vertices;
            var body = Renderer("Inner", vertices.Concat(vertices.Select(v => v + 4 * Vector3.right)).ToArray());
            var accessory = new GameObject("ScaleProxy").transform;
            accessory.SetParent(root.transform, false);
            accessory.localPosition = Vector3.right * 4;
            accessory.localScale = Vector3.zero;
            body.bones = new[] { body.rootBone, accessory };
            var mesh = body.sharedMesh;
            mesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            mesh.boneWeights =
                Enumerable.Range(0, 6).Select(i => new BoneWeight { boneIndex0 = i / 3, weight0 = 1 }).ToArray();
            var garment = Clothing(-.001f);
            Solve(Contact(body, garment));
            Assert.That(body.sharedMesh.vertices[0].z, Is.EqualTo(-.0015f).Within(1e-5));
            AssertVector(mesh.vertices[3], body.sharedMesh.vertices[3]);
            var result = Generate(body, garment, .001f, .05f);
            Assert.AreEqual(3, result.MovedVertices);
            var delta = new Vector3[6];
            delta[0] = Vector3.forward;
            var cache = SkinnedSurface.InverseSkinning(body, delta);
            delta[3] = Vector3.forward;
            Assert.Throws<InvalidOperationException>(() => SkinnedSurface.InverseSkinning(body, delta, cache));
        }

        [Test]
        public void OnlyEdgesThatRetainTheHidingBoneCanBeSplit()
        {
            var body = Clothing(0);
            var bones = Enumerable.Range(0, 8)
                            .Select(i =>
                                    {
                                        var bone = new GameObject("Bone" + i).transform;
                                        bone.SetParent(root.transform, false);
                                        return bone;
                                    })
                            .ToArray();
            body.bones = bones;
            body.sharedMesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 8).ToArray();
            body.sharedMesh.boneWeights =
                new[] { 4, 0, 0 }
                    .Select(i => new BoneWeight { boneIndex0 = i, boneIndex1 = i + 1, boneIndex2 = i + 2,
                                                  boneIndex3 = i + 3, weight0 = .25f, weight1 = .25f, weight2 = .25f,
                                                  weight3 = .25f })
                    .ToArray();
            var c = Contact(body, Clothing(-.001f));
            c.AdaptiveTessellation = true;
            var result = Solve(c);
            Assert.AreEqual(1, result.TrianglesAdded);
            var before = Bake(body);
            bones[7].localPosition = Vector3.forward;
            var after = Bake(body);
            var triangles = body.sharedMesh.triangles;
            for (int i = 0; i < triangles.Length; i += 3)
                Assert.IsTrue(triangles.Skip(i).Take(3).Any(v => (before[v] - after[v]).sqrMagnitude > .001f));
        }

        [Test]
        public void ARemainingBoundarySurvivesBothOffsetAndIndexCompaction()
        {
            var body = Body();
            var cloth =
                Renderer("Quad", new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.one - Vector3.forward });
            var m = cloth.sharedMesh;
            m.triangles = new[] { 0, 1, 2, 1, 3, 2 };
            var c = Contact(body, cloth);
            c.BoundarySelection = ContactEdgeMode.SelectedLoops;
            var pick = new ContactEdge { Renderer = cloth, Vertex = 0, LocalPoint = m.vertices[0],
                                         Topology = EdgeInfluence.Topology(4, m.triangles) };
            c.SelectedLoops.Add(pick);
            Generate(cloth, body, .002f).Apply();
            var plan = Prepare(c);
            var v = cloth.sharedMesh.vertices;
            // Drop the selected vertex itself, and compact the other three.
            cloth.sharedMesh = Renderer("Cut", new[] { v[1], v[3], v[2] }).sharedMesh;
            var s = new ContactSurface(new SurfaceGraph(cloth), cloth, null, c, false, null);
            EdgeInfluence.Apply(s, new EdgeProfile(1, 5, c.EdgeProfile, c.BoundarySelection, plan.Loops));
            Assert.That(s.Edge, Is.All.EqualTo(1));
            Assert.AreEqual(Vector3.zero, pick.LocalPoint);
        }

        [TestCase(1, 3)]
        [TestCase(2, 15)]
        [TestCase(3, 18)]
        public void SubdivisionSharesDepthAndBudgetAcrossPasses(int levels, int expected)
        {
            var body = Clothing(0);
            var c = Contact(body, Clothing(-.001f));
            c.AdaptiveTessellation = true;
            c.AdditionalTriangles = 18;
            c.SubdivisionLevels = levels;
            var plan = Prepare(c);
            Assert.AreEqual(3, plan.Added);
            Assert.AreEqual(4, body.sharedMesh.triangles.Length / 3);
            Assert.AreEqual(0, body.sharedMesh.vertices[0].z);
            var result = Finish(c, plan);
            Assert.AreEqual(expected, result.TrianglesAdded);
            Assert.AreEqual(1 + expected, body.sharedMesh.triangles.Length / 3);
            Assert.That(body.sharedMesh.vertices[0].z, Is.EqualTo(-.0015f).Within(1e-5));
        }

        [Test]
        public void AnimatedContactDiscoveredAfterPreparationStillGetsRefined()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var garment = Clothing(.03f);
            garment.name = "Outer";
            var c = Contact(body, garment);
            c.AdaptiveTessellation = true;
            body.sharedMesh.AddBlendShapeFrame("Size", 100, Enumerable.Repeat(Vector3.forward * .031f, 3).ToArray(),
                                               null, null);
            var plan = Prepare(c);
            Assert.AreEqual(0, plan.Added);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Inner", typeof(SkinnedMeshRenderer), "blendShape.Size",
                               AnimationCurve.Linear(0, 0, 1, 100));
            var result = Finish(c, plan, services);
            Assert.AreEqual(2, result.Poses);
            Assert.AreEqual(3, result.TrianglesAdded);
            Assert.AreEqual(1, result.Shapes);
            Assert.That(body.GetBlendShapeWeight(0), Is.Zero);
        }

        [Test]
        public void FullyCollapsedSampleReleasesEarlierContact()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var garment = Clothing(-.001f);
            garment.name = "Outer";
            var c = Contact(body, garment);
            var collapse = garment.sharedMesh.vertices.Select(v => -v).ToArray();
            garment.sharedMesh.AddBlendShapeFrame("Hide", 100, collapse, null, null);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Outer", typeof(SkinnedMeshRenderer), "blendShape.Hide",
                               AnimationCurve.Linear(0, 0, 1, 100));
            var result = Solve(c, services);
            Assert.AreEqual(1, result.Shapes);
            Assert.That(body.sharedMesh.vertices[0].z, Is.EqualTo(-.0015f).Within(1e-5));
            body.SetBlendShapeWeight(0, 100);
            Assert.That(Bake(body)[0].z, Is.EqualTo(0).Within(1e-5));
        }

#if MFD_MA
        [TestCase(false)]
        [TestCase(true)]
        public void DeferredCutterSeesTheAuthoredTopologyBeforeGeneratedWeights(bool useCutter)
        {
            root.AddComponent<nadena.dev.ndmf.runtime.components.NDMFAvatarRoot>();
            var body = Clothing(0);
            body.name = "Inner";
            var c = Contact(body, Clothing(-.001f));
            c.AdaptiveTessellation = true;
            var reference = new AvatarObjectReference();
            reference.Set(body.gameObject);
            if (useCutter)
                root.AddComponent<ModularAvatarMeshCutter>().Object = reference;
            else
            {
                var changer = root.AddComponent<ModularAvatarShapeChanger>();
                changer.Threshold = .001f;
                body.sharedMesh.AddBlendShapeFrame(
                    "Hide", 100, new[] { Vector3.forward * .0015f, Vector3.zero, Vector3.zero }, null, null);
                changer.Shapes.Add(
                    new ChangedShape { Object = reference, ChangeType = ShapeChangeType.Delete, ShapeName = "Hide" });
            }
            var plan = Prepare(c);
            Assert.AreEqual(0, plan.Added);
            Assert.AreEqual(3, body.sharedMesh.vertexCount);
            Assert.AreEqual(3, Finish(c, plan).TrianglesAdded);
        }
#endif
#if MFD_TEST_AAO
        [TestCase(false)]
        [TestCase(true)]
        public void RemovalPreviewUsesTheCurrentProxyDeltas(bool removeOnProxy)
        {
            var original = Clothing(0);
            var proxy = Clothing(0);
            var selector = original.gameObject.AddComponent<Anatawa12.AvatarOptimizer.RemoveMeshByBlendShape>();
            selector.Initialize(1);
            selector.Tolerance = .001;
            selector.ShapeKeys.Add("Hide");
            var displaced = Enumerable.Repeat(Vector3.forward * .002f, 3).ToArray();
            var zero = new Vector3[3];
            var source = original.sharedMesh;
            source.AddBlendShapeFrame("Hide", 100, removeOnProxy ? zero : displaced, null, null);
            original.SetBlendShapeWeight(0, 15);
            var input = proxy.sharedMesh;
            input.AddBlendShapeFrame("Hide", 100, removeOnProxy ? displaced : zero, null, null);
            proxy.SetBlendShapeWeight(0, 25);
            var graph = new SurfaceGraph(proxy);
            var split = new AdaptiveSubdivision(graph);
            split.Select(graph, new[] { 0 }, .001f);
            int budget = 3;
            var candidate = split.Build(ref budget, original);
            if (candidate != null)
                ownedMeshes.Add(candidate);
            Assert.AreEqual(removeOnProxy ? 3 : 0, budget);
            Assert.AreSame(source, original.sharedMesh);
            Assert.AreSame(input, proxy.sharedMesh);
            Assert.AreEqual(15f, original.GetBlendShapeWeight(0));
            Assert.AreEqual(25f, proxy.GetBlendShapeWeight(0));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemovalBoundariesSurviveThresholdAndOppositeDeltas(bool inverted)
        {
            var body = Clothing(0);
            var selector = body.gameObject.AddComponent<Anatawa12.AvatarOptimizer.RemoveMeshByBlendShape>();
            selector.Initialize(1);
            selector.Tolerance = .001;
            selector.InvertSelection = inverted;
            selector.ShapeKeys.Add("Hide");
            var v = Vector3.forward * .0015f;
            body.sharedMesh.AddBlendShapeFrame(
                "Hide", 100, inverted ? new[] { v, -v, v } : new[] { v, Vector3.zero, Vector3.zero }, null, null);
            var c = Contact(body, Clothing(-.001f));
            c.AdaptiveTessellation = true;
            var plan = Prepare(c);
            var result = Finish(c, plan);
            Assert.AreEqual(0, result.TrianglesAdded);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, body.sharedMesh.triangles);
        }
#endif
    }
}
