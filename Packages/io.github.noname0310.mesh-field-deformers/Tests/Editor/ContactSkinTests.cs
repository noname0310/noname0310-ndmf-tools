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
        private void SkinPanel(SMR panel, Transform anchor, Transform moving, float amount,
                               float privateWeight = 0, bool reversed = false)
        {
            var privateBone = panel.bones[0];
            panel.bones = reversed ? new[] { moving, anchor, privateBone } : new[] { anchor, moving, privateBone };
            panel.rootBone = anchor;
            panel.sharedMesh.bindposes = panel.bones.Select(t => t.worldToLocalMatrix *
                                                                panel.transform.localToWorldMatrix).ToArray();
            panel.sharedMesh.boneWeights = Enumerable.Repeat(new BoneWeight {
                boneIndex0 = reversed ? 1 : 0, weight0 = 1 - amount - privateWeight,
                boneIndex1 = reversed ? 0 : 1, weight1 = amount, boneIndex2 = 2, weight2 = privateWeight
            }, panel.sharedMesh.vertexCount).ToArray();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SharedSkinTracksCompressionWithReorderedBones(bool enabled)
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var outer = Clothing(.001f);
            var a = body.bones[0];
            var b = lining.bones[0];
            SkinPanel(body, a, b, .12f);
            SkinPanel(lining, a, b, .19f);
            SkinPanel(outer, a, b, .32f, reversed: true);
            var original = outer.sharedMesh;
            var c = Contact(body, outer);
            Assert.IsTrue(c.AdaptSkinWeights);
            c.AdaptSkinWeights = enabled;
            Interleave(c, .5f, lining);
            var batch = Solve(c);
            Assert.AreEqual(enabled ? 6 : 0, batch.ReweightedVertices);
            Assert.AreEqual(.32f, original.boneWeights[0].weight1, .0001f);
            Assert.AreEqual(.001f, Bake(outer)[0].z, .00002f);
            b.localPosition = Vector3.back * .02f;
            float gap = Bake(outer)[0].z - Bake(body)[0].z;
            if (enabled)
                Assert.AreEqual(.001f, gap, .00002f);
            else
                Assert.Less(gap, 0);
        }

        [TestCase(true, .24f)]
        [TestCase(false, .34f)]
        public void TightBackFacingLiningCanFollowKnownBones(bool filter, float expected)
        {
            var body = Clothing(0);
            var lining = Clothing(.0005f);
            var a = body.bones[0];
            var b = lining.bones[0];
            SkinPanel(body, a, b, .24f);
            SkinPanel(lining, a, b, .34f);
            lining.sharedMesh.triangles = new[] { 2, 1, 0 };
            lining.sharedMesh.normals = Enumerable.Repeat(Vector3.back, 3).ToArray();
            var c = Contact(body, lining);
            c.FilterContactByBoneWeights = filter;
            Solve(c);
            Assert.AreEqual(expected, lining.sharedMesh.boneWeights[0].weight1, .0001f);
        }

#if MFD_MA
        [TestCase(true, .18f)]
        [TestCase(false, .32f)]
        public void RetainedJointsUseOnlyDeclaredCorrespondence(bool capture, float expected)
        {
            root.AddComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
            Transform Bone(Transform parent, string name)
            {
                var child = new GameObject(name).transform;
                child.SetParent(parent, false);
                return child;
            }
            var rig = Bone(root.transform, "Base");
            var copy = Bone(root.transform, "Copy");
            var anchor = Bone(rig, "A");
            var moving = Bone(rig, "B");
            var retained = Bone(copy, "Outfit_B");
            var body = Clothing(0);
            var outer = Clothing(.0006f);
            SkinPanel(body, anchor, moving, .18f);
            SkinPanel(outer, anchor, retained, .32f);
            var merge = copy.gameObject.AddComponent<nadena.dev.modular_avatar.core.ModularAvatarMergeArmature>();
            merge.prefix = "Outfit_";
            merge.mergeTarget.Set(rig.gameObject);
            var c = Contact(body, outer);
            var bindings = new ContactSkinBindings();
            if (capture) bindings.CaptureRig(root.transform, new[] { c });
            retained.SetParent(moving, false);
            retained.name = "Retained";
            Object.DestroyImmediate(copy.gameObject);

            var batch = new ContactBatch(new ContactGroup(c), root.transform, 0, bindings: bindings);
            batch.Run();
            foreach (var o in batch.Outputs)
                if (o.Result != null) ownedMeshes.Add(o.Result);
            Assert.AreSame(retained, outer.bones[1]);
            Assert.AreEqual(expected, outer.sharedMesh.boneWeights[0].weight1, .0001f);
        }
#endif

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void PreservePinsPrivateBonesAndIncompatibleBindSpaces(bool pin, bool incompatible)
        {
            var body = Clothing(0);
            var outer = Clothing(.001f);
            var a = body.bones[0];
            var b = new GameObject("Shared").transform;
            b.SetParent(root.transform, false);
            SkinPanel(body, a, b, .1f);
            SkinPanel(outer, a, b, .3f, .2f);
            var c = Contact(body, outer);
            if (incompatible)
            {
                var binds = outer.sharedMesh.bindposes;
                binds[1] = Matrix4x4.Scale(new Vector3(1, .997f, 1));
                outer.sharedMesh.bindposes = binds;
            }
            if (pin)
                c.Masks.Add(new ContactRegion { Renderer = outer, Control = ContactControl.Pin,
                    Value = 1, Center = root.transform, Size = Vector3.one });
            var rest = Bake(outer);
            Solve(c);
            var row = outer.sharedMesh.boneWeights[0];
            Assert.AreEqual(pin || incompatible ? .3f : .08f,
                            row.boneIndex1 == 1 ? row.weight1 : row.weight2, .0001f);
            Assert.AreEqual(.2f, row.boneIndex1 == 2 ? row.weight1 : row.weight2, .0001f);
            AssertVector(rest[0], Bake(outer)[0]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedSkinSplitSuppliesTheOriginalJointWithoutTransferringVisibility(bool hidden)
        {
            var body = Clothing(0);
            var glove = Clothing(.001f);
            var hand = body.bones[0];
            var twist = glove.bones[0];
            SkinPanel(body, hand, twist, .08f);
            SkinPanel(glove, hand, twist, .28f);
            var settings = Contact(body, glove);
            var group = new ContactGroup(settings);
            var bindings = new ContactSkinBindings();
            bindings.Capture(group);

            var buffer = new GameObject("Buffer").transform;
            buffer.SetParent(hand, false);
            var toggle = new GameObject("Section").transform;
            toggle.SetParent(buffer, false);
            body.bones = body.bones.Append(toggle).ToArray();
            var mesh = body.sharedMesh;
            mesh.bindposes = mesh.bindposes.Append(mesh.bindposes[0]).ToArray();
            var weights = mesh.boneWeights;
            weights[0].boneIndex0 = 3;
            mesh.boneWeights = weights;
            if (hidden) SampleScale(toggle, Vector3.one * float.NaN);

            var batch = new ContactBatch(group, root.transform, 0, bindings: bindings);
            batch.Run();
            foreach (var o in batch.Outputs) if (o.Result != null) ownedMeshes.Add(o.Result);
            Assert.AreEqual(3, body.sharedMesh.boneWeights[0].boneIndex0);
            Assert.AreSame(toggle, body.bones[3]);
            Assert.AreEqual(hidden, float.IsNaN(toggle.localScale.x));
            Assert.IsFalse(glove.bones.Contains(toggle));
            foreach (var row in glove.sharedMesh.boneWeights)
            {
                Assert.AreEqual(0, row.boneIndex0);
                Assert.AreEqual(.92f, row.weight0, .0002f);
            }
            if (hidden) SampleScale(toggle, Vector3.one);
            hand.localRotation = Quaternion.Euler(0, 0, 45);
            var inner = Bake(body);
            var outer = Bake(glove);
            for (int i = 0; i < inner.Length; i++)
                Assert.That(Vector3.Distance(inner[i], outer[i]), Is.EqualTo(.001f).Within(.00002f));
        }

        [TestCase("authored")]
        [TestCase("offset")]
        [TestCase("bind")]
        public void IncompleteSkinSamplesCannotAmplifyTheRemainingInfluence(string reason)
        {
            var body = Clothing(0);
            var glove = Clothing(.001f);
            var hand = body.bones[0];
            var twist = glove.bones[0];
            SkinPanel(body, hand, twist, .001f);
            SkinPanel(glove, hand, twist, .1f);
            var group = new ContactGroup(Contact(body, glove));
            var bindings = new ContactSkinBindings();
            if (reason != "authored") bindings.Capture(group);
            var joint = new GameObject("Joint").transform;
            joint.SetParent(hand, false);
            if (reason == "offset") joint.localPosition = .01f * Vector3.up;
            body.bones = body.bones.Append(joint).ToArray();
            var mesh = body.sharedMesh;
            var bind = reason == "bind" ? Matrix4x4.Translate(Vector3.right * .001f) : mesh.bindposes[0];
            mesh.bindposes = mesh.bindposes.Append(bind).ToArray();
            var weights = mesh.boneWeights;
            weights[0].boneIndex0 = 3;
            mesh.boneWeights = weights;
            if (reason == "authored") bindings.Capture(group);
            Assert.IsNull(bindings.Aliases(body));
            var batch = new ContactBatch(group, root.transform, 0, bindings: bindings);
            batch.Run();
            foreach (var o in batch.Outputs) if (o.Result != null) ownedMeshes.Add(o.Result);
            var row = glove.sharedMesh.boneWeights[0];
            Assert.AreEqual(0, row.boneIndex0);
            Assert.That(row.weight0, Is.InRange(.898f, .902f));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SharedRigRejectsAWeightDonorOnAnotherStrongBranch(bool filter)
        {
            var (c, a, b) = ForkContact();
            c.AdaptSkinWeights = true;
            c.FilterContactByBoneWeights = filter;
            var glove = c.OuterMeshes[0];
            // Keep both arms in the rig, with only the wrong one in range.
            var inner = c.InnerMeshes[0].sharedMesh;
            var support = inner.vertices;
            for (int i = 3; i < support.Length; i++) support[i].z = -.03f;
            inner.vertices = support;
            var points = glove.sharedMesh.vertices;
            for (int i = 0; i < points.Length; i++) points[i].z = .001f;
            glove.sharedMesh.vertices = points;
            SkinPanel(glove, b, a, .03f);
            Solve(c);
            var row = glove.sharedMesh.boneWeights[0];
            Assert.AreEqual(filter ? 0 : 1, row.boneIndex0);
        }

        private static float Influence(SMR renderer, int vertex, int slot)
        {
            var w = renderer.sharedMesh.boneWeights[vertex];
            return (w.boneIndex0 == slot ? w.weight0 : 0) + (w.boneIndex1 == slot ? w.weight1 : 0) +
                   (w.boneIndex2 == slot ? w.weight2 : 0) + (w.boneIndex3 == slot ? w.weight3 : 0);
        }

        [TestCase(true, false, .0035f, .12f, .13f)]
        [TestCase(true, true, .0035f, .16f, .2501f)]
        [TestCase(true, true, .001f, 0, .0001f)]
        [TestCase(false, true, .0035f, .12f, .13f)]
        public void OnlyAnUnsupportedSpanProtectsTheAuthoredSplit(bool enabled, bool free, float height,
                                                                  float min, float max)
        {
            var (c, a, b) = ForkContact(0);
            var body = c.InnerMeshes[0];
            var panel = c.OuterMeshes[0];
            var surface = body.sharedMesh.vertices;
            for (int i = 3; i < surface.Length; i++) surface[i].x += .05f;
            body.sharedMesh.vertices = surface;
            var p = panel.sharedMesh.vertices;
            p[0] = new Vector3(0, 0, height);
            p[1] = new Vector3(.002f, 0, height);
            p[2] = new Vector3(0, .002f, free ? .007f : height);
            panel.sharedMesh.vertices = p;
            SkinPanel(panel, a, b, .25f);
            c.AdaptSkinWeights = true;
            c.InfluenceMm = 20;
            Assert.IsFalse(c.StabilizeNarrowGaps);
            c.StabilizeNarrowGaps = enabled;
            Solve(c);
            float right = Influence(panel, 0, 1);
            Assert.That(right, Is.InRange(min, max));
            Assert.That(Influence(panel, 0, 0) + right, Is.EqualTo(1).Within(.0001f));
        }

        private const int NoPin = 0, BodyPin = 1, PanelPin = 2;

        [TestCase(true, true, false, NoPin, false)]
        [TestCase(false, true, false, NoPin, false)]
        [TestCase(true, false, false, NoPin, false)]
        [TestCase(true, true, true, NoPin, false)]
        [TestCase(true, true, false, BodyPin, false)]
        [TestCase(true, true, false, NoPin, true)]
        [TestCase(true, true, false, PanelPin, false)]
        public void NarrowGapChangesOnlyOpposingIndependentSupports(bool enabled, bool opposed,
                                                                    bool sameMotion, int pin, bool shared)
        {
            var flat = new[] { new Vector3(-.004f, -.004f, 0), new Vector3(.004f, -.004f, 0),
                               new Vector3(0, .004f, 0) };
            var body = Renderer("Receiver", flat.Concat(flat.Select(v => v + .004f * Vector3.forward)).ToArray());
            var band = Renderer("Panel", flat.Select(v => v + .001f * Vector3.forward).ToArray());
            var anchor = body.rootBone;
            var left = band.rootBone;
            var right = new GameObject("Other side").transform;
            left.SetParent(anchor, false);
            right.SetParent(anchor, false);
            body.sharedMesh.triangles = new[] { 0, 1, 2, 3, opposed ? 5 : 4, opposed ? 4 : 5 };
            body.sharedMesh.normals = Enumerable.Range(0, 6)
                .Select(i => i < 3 || !opposed ? Vector3.forward : Vector3.back).ToArray();
            body.bones = new[] { anchor, left, right };
            body.sharedMesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 3).ToArray();
            body.sharedMesh.boneWeights = Enumerable.Range(0, 6).Select(i => new BoneWeight {
                boneIndex0 = 0, weight0 = .55f, boneIndex1 = i < 3 || sameMotion ? 1 : 2, weight1 = .45f
            }).ToArray();
            SkinPanel(band, anchor, left, .45f);
            if (shared)
            {
                // Vertex zero acquires the moving bone during fitting.
                // Other vertices keep that slot in the active palette.
                var rows = band.sharedMesh.boneWeights;
                rows[0] = new BoneWeight { boneIndex0 = 0, weight0 = 1 };
                band.sharedMesh.boneWeights = rows;
            }
            var c = Contact(body, band);
            c.StabilizeNarrowGaps = enabled;
            c.ClearanceMm = 0;
            if (pin != NoPin)
                c.Masks.Add(new ContactRegion { Renderer = pin == BodyPin ? body : band,
                                               Control = ContactControl.Pin,
                                               Operation = ContactOperation.Set, Value = 1, Center = anchor,
                                               Shape = ContactRegionShape.Sphere, Size = Vector3.one });
            var original = body.sharedMesh;
            if (shared)
            {
                var first = Contact(body, Clothing(.05f));
                var group = ContactGroup.Collect(new[] { first, c }).Single();
                var batch = new ContactBatch(group, root.transform, 0);
                batch.Run();
                foreach (var o in batch.Outputs)
                    if (o.Result != null) ownedMeshes.Add(o.Result);
            }
            else Solve(c);
            float w = Influence(body, 0, 1);
            if (enabled && opposed && !sameMotion && pin == NoPin)
            {
                Assert.That(w, Is.InRange(.01f, .44f));
                Assert.That(Influence(band, 0, 1), Is.EqualTo(w).Within(.0001f));
            }
            else Assert.That(w, Is.EqualTo(.45f).Within(.0001f));
            Assert.That(Influence(body, 0, 0) + w, Is.EqualTo(1).Within(.0001f));
            Assert.That(original.boneWeights[0].weight1, Is.EqualTo(.45f).Within(.0001f));
            Assert.That(Bake(band)[0].z, Is.EqualTo(.001f).Within(.00001f));
        }

        [Test]
        public void MovedBaseResamplesItsOwnTangentField()
        {
            var body = Clothing(0);
            var b = new GameObject("Joint").transform;
            b.SetParent(root.transform, false);
            SkinPanel(body, body.bones[0], b, .1f);
            var weights = body.sharedMesh.boneWeights;
            weights[1].weight0 = .6f;
            weights[1].weight1 = .4f;
            body.sharedMesh.boneWeights = weights;
            var c = Contact(body);
            var output = new SurfaceOutput(body, body);
            var surface = new ContactSurface(new SurfaceGraph(body), body, new ContactRig(root.transform, c),
                                             c, true, null);
            var motions = new Dictionary<(SurfaceOutput, int), Vector3[]> {
                [(output, 0)] = new[] { Vector3.right * .1f, Vector3.zero, Vector3.zero }
            };
            var field = new ContactWeightField(output, surface, 0, 0, 0, motions);
            var animation = new ContactAnimation(c, root.transform, new[] { body }, new SMR[0], null);
            ContactWeightField.Solve(new List<ContactWeightField> { field }, animation);
            output.Skin.Commit(output);
            ownedMeshes.Add(output.Result);
            Assert.AreEqual(.25f, output.Result.boneWeights[0].weight1, .0001f);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AnimatedMultiFramePulseUsesOneChannelAndResetsAtTheEnd(bool gated)
        {
            var body = Clothing(0);
            body.name = "Inner";
            var shell = Clothing(.0005f);
            shell.name = "Shirt";
            var c = Contact(body, shell);
            var delta = Enumerable.Repeat(Vector3.back * .006f, 3).ToArray();
            shell.sharedMesh.AddBlendShapeFrame("Ripple", 12.5f, delta, null, null);
            shell.sharedMesh.AddBlendShapeFrame("Ripple", 65, delta, null, null);
            shell.sharedMesh.AddBlendShapeFrame("Ripple", 100, new Vector3[3], null, null);
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Shirt", typeof(SMR), "blendShape.Ripple", AnimationCurve.Linear(0, 0, 1, 100));
            if (gated)
                clip.SetFloatCurve("Shirt", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            var batch = Solve(c, services);
            Assert.AreEqual(3, batch.Poses, "The zero endpoint needs no solve.");
            Assert.AreEqual(1, batch.Shapes);
            Assert.AreEqual(3, batch.ShapeFrames);
            Assert.AreEqual(1, body.sharedMesh.blendShapeCount);
            Assert.AreEqual(3, body.sharedMesh.GetBlendShapeFrameCount(0));
            Assert.AreEqual(12.5f, body.sharedMesh.GetBlendShapeFrameWeight(0, 0));
            Assert.AreEqual(65, body.sharedMesh.GetBlendShapeFrameWeight(0, 1));
            Assert.AreEqual(100, body.sharedMesh.GetBlendShapeFrameWeight(0, 2));
            Assert.AreEqual(gated ? 2 : 1, controller.Layers.Count());
            if (!gated)
            {
                var b = clip.GetFloatCurveBindings().Single(x => x.path == "Inner");
                Assert.That(clip.GetFloatCurve(b).Evaluate(.5f), Is.EqualTo(50).Within(.0001));
            }
            foreach (float w in new[] { 0f, 6.25f, 12.5f, 30f, 65f, 82.5f, 100f })
            {
                shell.SetBlendShapeWeight(0, w);
                body.SetBlendShapeWeight(0, w);
                Assert.That(Bake(shell)[0].z - Bake(body)[0].z, Is.EqualTo(.0005f).Within(.00001f), $"At {w}");
            }
        }

        [Test]
        public void AuthoredFrameWithNoContactSeparatesTwoPeaks()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var shell = Clothing(.0005f);
            shell.name = "Shirt";
            var c = Contact(body, shell);
            c.ShapeSamples = 2;
            foreach (var w in new[] { 25, 50, 100 })
                shell.sharedMesh.AddBlendShapeFrame("Pulse", w,
                    Enumerable.Repeat(Vector3.back * (w == 50 ? -.004f : .004f), 3).ToArray(), null, null);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Shirt", typeof(SMR), "blendShape.Pulse", AnimationCurve.Linear(0, 0, 1, 100));
            var batch = Solve(c, services);
            Assert.AreEqual(4, batch.Poses, "Do not sample 50 twice.");
            Assert.AreEqual(1, batch.Shapes);
            Assert.AreEqual(3, batch.ShapeFrames);
            foreach (float w in new[] { 25f, 50f, 100f })
            {
                body.SetBlendShapeWeight(0, w);
                Assert.That(Bake(body)[0].z, Is.EqualTo(w == 50 ? 0 : -.004f).Within(.00001f));
            }
        }

        [Test]
        public void NonzeroSetupPacksEachSideInItsOwnIncreasingWeightOrder()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var shell = Clothing(.0005f);
            shell.name = "Shirt";
            var c = Contact(body, shell);
            foreach (var w in new[] { 10, 40, 70, 100 })
                shell.sharedMesh.AddBlendShapeFrame("Pulse", w,
                    Enumerable.Repeat(Vector3.back * (w == 10 ? .006f : w == 70 ? .003f : 0), 3).ToArray(), null, null);
            shell.SetBlendShapeWeight(0, 40);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Shirt", typeof(SMR), "blendShape.Pulse", AnimationCurve.Linear(0, 0, 1, 100));
            var batch = Solve(c, services);
            Assert.AreEqual(2, batch.Shapes);
            Assert.AreEqual(4, batch.ShapeFrames);
            Assert.AreEqual(40, shell.GetBlendShapeWeight(0));
            Assert.AreEqual(75, body.sharedMesh.GetBlendShapeFrameWeight(0, 0));
            Assert.AreEqual(50, body.sharedMesh.GetBlendShapeFrameWeight(1, 0));
            foreach (float w in new[] { 0f, 10f, 30f, 40f, 70f, 85f, 100f })
            {
                shell.SetBlendShapeWeight(0, w);
                body.SetBlendShapeWeight(0, 100 * Mathf.InverseLerp(40, 0, w));
                body.SetBlendShapeWeight(1, 100 * Mathf.InverseLerp(40, 100, w));
                Assert.That(Bake(shell)[0].z - Bake(body)[0].z, Is.EqualTo(.0005f).Within(.00001f), $"At {w}");
            }
        }

        [Test]
        public void SparseSamplesPreserveShadingAndClearAbsentVertices()
        {
            var frame = new SurfaceOutput.Frame(new Vector3[8], new Vector3[8], new Vector3[8]);
            frame.Positions[1] = Vector3.forward;
            frame.Normals[3] = Vector3.right;
            frame.Tangents[6] = Vector3.up;
            var sample = new SurfaceOutput.Frame.Sample(frame);
            SurfaceOutput.Frame scratch = null;
            var restored = sample.Expand(ref scratch, 8);
            CollectionAssert.AreEqual(frame.Positions, restored.Positions);
            CollectionAssert.AreEqual(frame.Normals, restored.Normals);
            CollectionAssert.AreEqual(frame.Tangents, restored.Tangents);
            Assert.IsTrue(default(SurfaceOutput.Frame.Sample).Expand(ref scratch, 8).Empty());
        }

        [Test]
        public void ReverseAndRescaledFramesShareOneDriverInterval()
        {
            var panel = Clothing(0);
            foreach (float weight in new[] { 20, 40, 100 })
                panel.sharedMesh.AddBlendShapeFrame("Shape", weight, new Vector3[3], null, null);
            var signal = new ContactAnimation.Signal { Start = 50 };
            signal.Outputs.Add((panel, 0, 0, -2));
            CollectionAssert.AreEqual(new float[] { 50, 40, 30, 25, 0 },
                                      ContactAnimation.SampleKnots(signal, 0, 2));
        }
    }
}
