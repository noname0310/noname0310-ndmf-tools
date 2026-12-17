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
