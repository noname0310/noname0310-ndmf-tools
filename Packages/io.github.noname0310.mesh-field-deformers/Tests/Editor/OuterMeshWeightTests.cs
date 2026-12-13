using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [Test]
        public void OuterWeightsFollowReferencesThroughReorderRemovalAndReplacement()
        {
            var a = Clothing();
            var b = Clothing();
            var c = Contact(Body(), a, b);
            using var data = new SerializedObject(c);
            var list = data.FindProperty(nameof(c.OuterMeshes));
            var weights = data.FindProperty(nameof(c.OuterMeshWeights));
            Assert.AreEqual(1, c.GetOuterWeight(a));
            OuterMeshWeightControl.Set(weights, a, .25f);
            OuterMeshWeightControl.Set(weights, b, .75f);
            list.MoveArrayElement(1, 0);
            data.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreEqual(.75f, c.GetOuterWeight(c.OuterMeshes[0]));
            Assert.AreEqual(.25f, c.GetOuterWeight(c.OuterMeshes[1]));
            list.GetArrayElementAtIndex(0).objectReferenceValue = null;
            list.DeleteArrayElementAtIndex(0);
            OuterMeshWeightControl.Prune(weights, list);
            data.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreEqual(.25f, c.GetOuterWeight(c.OuterMeshes.Single()));
            Assert.AreEqual(1, c.OuterMeshWeights.Count);
            list.GetArrayElementAtIndex(0).objectReferenceValue = b;
            OuterMeshWeightControl.Prune(weights, list);
            data.ApplyModifiedPropertiesWithoutUndo();
            Assert.IsEmpty(c.OuterMeshWeights);
            Assert.AreEqual(1, c.GetOuterWeight(b));
        }

        [Test]
        public void ZeroWeightExcludesGeometryAndAnimation()
        {
            var inner = Clothing(0);
            inner.name = "Inner";
            var skipped = Clothing(-.004f);
            skipped.name = "Skipped";
            var retained = Clothing(-.001f);
            retained.name = "Active";
            var c = Contact(inner, skipped, retained);
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = skipped, Weight = 0 });
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("Skipped", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            var batch = Solve(c, services);
            Assert.AreEqual(0, batch.Shapes);
            Assert.AreEqual(0, controller.Parameters.Count);
            Assert.IsFalse(batch.Outputs.Any(o => o.Original == skipped));
            Assert.AreEqual(-.0015f, Bake(inner)[0].z, 1e-5f);
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = retained, Weight = 0 });
            Assert.IsEmpty(ContactGroup.Collect(new[] { c }));
        }

        [Test]
        public void WeightedFixedGarmentsUseSeparateContactBounds()
        {
            var inner = Clothing(0);
            var a = Clothing(-.0035f);
            var b = Clothing(-.0015f);
            var c = Contact(inner, a, b);
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = a, Weight = .25f });
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = b, Weight = .75f });
            var batch = Solve(c);
            Assert.AreEqual(-.0015f, Bake(inner)[0].z, 1e-5f);
            Assert.Less(batch.MaxResidual, .00001f);
        }

        [TestCase(1f)]
        [TestCase(.5f)]
        [TestCase(.25f)]
        public void PullAndBodyMotionAreWeightedOnce(float weight)
        {
            var inner = Clothing(0);
            var garment = Clothing(.0005f);
            var c = Contact(inner, garment);
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.Tension = 0;
            c.EdgePressure = false;
            c.BaseSoftness = 1;
            c.CompressionMm = 2;
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = garment, Weight = weight });
            Solve(c);
            float pull = Bake(garment)[0].z - .0005f;
            Assert.AreEqual(-.002f * weight, pull, 1e-5f);
            Assert.AreEqual(pull, Bake(inner)[0].z, 1e-5f);
        }

        [Test]
        public void PositiveInnerTargetScalesWithTheGarment()
        {
            var inner = Clothing(0);
            var garment = Clothing(.006f);
            var c = Contact(inner, garment);
            c.BaseSoftness = 1;
            c.InnerOffsetMm = 2;
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = garment, Weight = .5f });
            Solve(c);
            Assert.AreEqual(.001f, Bake(inner)[0].z, 1e-5f);
        }

        [Test]
        public void DraggingOneRowOnlyStagesThatGarmentAndTheBody()
        {
            var inner = Clothing(0);
            var a = Clothing(.0005f);
            var b = Clothing(.002f);
            var c = Contact(inner, a, b);
            c.CompressionMm = 2;
            c.PullOuterMeshIn = true;
            c.OuterMeshWeights.Add(new OuterMeshWeight { Renderer = a, Weight = .5f });
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                var one = batch.Outputs.Single(o => o.Original == a);
                var two = batch.Outputs.Single(o => o.Original == b);
                var body = batch.Outputs.Single(o => o.Original == inner);
                var baseline = one.Result.vertices;
                ContactDragPreview.ShowWeight(c, a, .25f);
                Assert.NotNull(one.Draft);
                Assert.IsNull(two.Draft);
                Assert.NotNull(body.Draft);
                AssertVector((baseline[0] + one.Source.vertices[0]) * .5f, one.Draft.vertices[0]);
                ContactDragPreview.ShowWeight(c, b, .5f);
                Assert.IsNull(one.Draft);
                Assert.NotNull(two.Draft);
                ContactDragPreview.End(c);
                Assert.IsTrue(batch.Outputs.All(o => o.Draft == null));
                CollectionAssert.AreEqual(baseline, one.Result.vertices);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }
    }
}
