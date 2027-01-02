using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using Stencil = Noname.AvatarTools.Editor.MotionClearance.Stencil;
using Term = Noname.AvatarTools.Editor.MotionClearance.Term;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [Test]
        public void SharedStripBalancesBothSupportsAndKeepsPins()
        {
            float[] Fit(bool reverse)
            {
                var rows = new MotionClearance();
                var face = new Stencil(0, 1, 2, Vector3.one / 3);
                foreach (var sign in reverse ? new[] { 1, -1 } : new[] { -1, 1 })
                {
                    int start = rows.Begin;
                    rows.Add(new Term(.001f, .001f, sign * .001f * Vector3.right));
                    rows.Constrain(face, start, Vector3.one * (MotionClearance.MaxRelease / 3), 0, .002f);
                }
                var retain = new float[3];
                rows.FitWeights(retain);
                Assert.That(retain[0], Is.EqualTo(0).Within(1e-6f));
                var release = new float[3];
                rows.Release(retain, new[] { 0f, 1f, 1f }, release);
                return release;
            }

            var x = Fit(false);
            Assert.AreEqual(0, x[0]);
            Assert.That(x[1], Is.EqualTo(1).Within(.0001f));
            Assert.That(x[2], Is.EqualTo(1).Within(.0001f));
            CollectionAssert.AreEqual(x, Fit(true));
        }

        [Test]
        public void ExistingGapAndOriginalIntersectionsAreNotExtraPull()
        {
            var rows = new MotionClearance();
            var face = new Stencil(0, 1, 2, Vector3.one / 3);
            rows.Add(new Term(.001f, .001f, Vector3.zero));
            rows.Constrain(face, 0, Vector3.one, .002f, .003f);
            Assert.AreEqual(0, rows.Count);
            rows.Add(new Term(.001f, .0005f, Vector3.zero));
            rows.Constrain(face, 0, Vector3.one, -.001f, -.001f);
            Assert.AreEqual(0, rows.Count);
            rows.Add(new Term(.0002f, .001f, Vector3.left * .0008f));
            rows.Constrain(face, 0, Vector3.one, .0001f, .001f);
            var retain = new float[3];
            rows.FitWeights(retain);
            Assert.That(retain[0], Is.GreaterThan(.9f));
        }

        [Test]
        public void PullReleaseIsBoundedAndDoesNotEditCachedMotion()
        {
            var graph = new SurfaceGraph(Clothing(0), false);
            var guard = new PullRelease(graph, Enumerable.Repeat(Vector3.forward, 3).ToArray(),
                                        new[] { 1f, 0f, 1f }, true);
            var delta = new[] { Vector3.back * .005f, Vector3.back * .002f, Vector3.forward * .003f };
            var original = (Vector3[])delta.Clone();
            var result = guard.Apply(delta);
            CollectionAssert.AreEqual(original, delta);
            Assert.AreEqual(delta[0].z + MotionClearance.MaxRelease, result[0].z, 1e-7f);
            Assert.AreEqual(delta[1], result[1]);
            Assert.AreEqual(delta[2], result[2]);
            CollectionAssert.AreEqual(result, guard.Apply(delta));
            var stationary = new Vector3[3];
            Assert.AreSame(stationary, guard.Apply(stationary));
        }

        [Test]
        public void MotionFitProtectsAllCombinationsOfCornerRollbacks()
        {
            var rows = new MotionClearance();
            for (int i = 0; i < 2; i++)
            {
                int start = rows.Begin;
                rows.Add(new Term(0, .001f, -.001f * Vector3.right));
                rows.Constrain(new Stencil(i, i, i, Vector3.right), start, Vector3.zero, 0, .002f);
            }
            // Together the edits would cancel. A later pin may undo just one.
            rows.Add(new Term(0, 0, new Vector3(.0006f, -.0006f, 0)));
            rows.Constrain(new Stencil(0, 1, 1, new Vector3(.5f, .5f, 0)), 2,
                           Vector3.zero, .0001f, .001f);
            var retain = new float[2];
            rows.FitWeights(retain);
            Assert.That(retain[0], Is.InRange(.16f, .21f));
            Assert.That(retain[1], Is.InRange(.16f, .21f));
        }

        [Test]
        public void MotionFitDoesNotTradeAClearSideForTheOtherSide()
        {
            var rows = new MotionClearance();
            var corner = new Stencil(0, 0, 0, Vector3.right);
            rows.Add(new Term(0, .001f, -.001f * Vector3.right));
            rows.Constrain(corner, 0, Vector3.zero, 0, .002f);
            rows.Add(new Term(.001f, 0, .001f * Vector3.right));
            rows.Constrain(corner, 1, Vector3.zero, .0001f, .002f);
            var retain = new float[1];
            rows.FitWeights(retain);
            Assert.That(retain[0], Is.InRange(.1f, .126f));
        }

        [TestCase(true, false, true, false)]
        [TestCase(false, false, true, false)]
        [TestCase(true, true, true, false)]
        [TestCase(true, false, false, false)]
        [TestCase(true, false, true, true)]
        public void MovingSupportInsideCoarseTriangle(bool enabled, bool common, bool adjust, bool constraint)
        {
            var body = Clothing(0);
            var shell = Clothing(.002f);
            var a = body.bones[0];
            var b = new GameObject("Joint").transform;
            b.SetParent(root.transform, false);
            var mesh = body.sharedMesh;
            mesh.vertices = mesh.vertices.Concat(new[] { new Vector3(0, -.03333333f, 0) }).ToArray();
            mesh.normals = Enumerable.Repeat(Vector3.forward, 4).ToArray();
            mesh.triangles = new[] { 0, 1, 3, 1, 2, 3, 2, 0, 3 };
            SkinPanel(body, a, b, .2f);
            SkinPanel(shell, a, b, .2f, reversed: true);
            var weights = mesh.boneWeights;
            if (!common)
                weights[3] = new BoneWeight { boneIndex0 = 0, weight0 = .74f, boneIndex1 = 1, weight1 = .26f };
            mesh.boneWeights = weights;

            var c = Contact(body, shell);
            Assert.IsTrue(c.ProtectAnimatedClearance);
            c.ProtectAnimatedClearance = enabled;
            c.AdaptSkinWeights = adjust;
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.InteriorFit = c.EdgeFit = 1;
            c.ClearanceMm = 0;
            if (constraint) b.gameObject.AddComponent<UnityEngine.Animations.PositionConstraint>();
            else c.SoftBones.Add(new BoneInfluence { Bone = b });
            Solve(c);
            b.localPosition = Vector3.forward * .01f;
            var p = Bake(shell);
            float clearance = (p[0].z + p[1].z + p[2].z) / 3 - Bake(body)[3].z;
            if (common) Assert.That(clearance, Is.EqualTo(0).Within(.00002f));
            else if (enabled && adjust) Assert.That(clearance, Is.GreaterThan(0));
            else Assert.That(clearance, Is.LessThan(-.0004f));
        }
    }
}
