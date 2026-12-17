using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private OptimizationPlan PosePlan(AnimationUsage usage, bool enabled = true, bool proportional = true,
            bool shapeRounding = true, bool animationRounding = true, bool regroup = false,
            bool reader = false, params string[] preserve) => OptimizationPlan.Create(renderer, usage, proportional,
            new HashSet<string>(preserve), observeAllVertices: reader, allowSmallNumericalDifferences: shapeRounding,
            allowAnimationOutputRounding: animationRounding, regroupOnly: regroup, optimizeCumulative: enabled);

        private Mesh PoseInputs(params string[] names)
        {
            var mesh = Mesh();
            for (int i = 0; i < names.Length; i++)
                Frame(mesh, names[i], 100, new Vector3(.01f * (i + 1), -.02f, .01f));
            renderer.sharedMesh = mesh;
            return mesh;
        }

        private static AnimationCurve Ramp(float enter, float finish, float reset)
        {
            var keys = new List<Keyframe>();
            if (enter != 0) keys.Add(new Keyframe(0, 0));
            float slope = 100 / (finish - enter);
            keys.Add(new Keyframe(enter, 0, 0, slope));
            keys.Add(new Keyframe(finish, 100, slope, float.PositiveInfinity));
            keys.Add(new Keyframe(reset, 0, float.PositiveInfinity, 0));
            return new AnimationCurve(keys.ToArray()) { preWrapMode = WrapMode.ClampForever, postWrapMode = WrapMode.ClampForever };
        }

        [Test]
        public void CumulativeShape_SortsByAnimationAndKeepsNonAdjacentFadesAndDefaults()
        {
            var mesh = PoseInputs("tail", "start", "middle");
            renderer.SetBlendShapeWeight(0, 5); renderer.SetBlendShapeWeight(1, 88); renderer.SetBlendShapeWeight(2, 48);
            var slide = Clip("start", "middle", "tail");
            var a = Ramp(0, 1, 6); var b = Ramp(1, 2, 6); var c = Ramp(3, 4, 6);
            AnimationUtility.SetEditorCurve(slide, Binding("start"), a);
            AnimationUtility.SetEditorCurve(slide, Binding("middle"), b);
            AnimationUtility.SetEditorCurve(slide, Binding("tail"), c);
            var (usage, controller) = Usage(slide, Clip("start", "middle", "tail"));
            var plan = PosePlan(usage);
            Assert.That(plan.Poses.Select(x => x.Name), Is.EqualTo(new[] { "start", "middle", "tail" }));
            Assert.That(plan.Removed, Is.Empty);
            var output = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            plan.RewriteCurves();
            MeshOptimization.Apply(plan, output);
            Assert.That(Enumerable.Range(0, 3).Select(renderer.GetBlendShapeWeight), Is.EqualTo(new[] { 5, 40, 43 }));
            var moving = controller.AllReachableNodes().OfType<VirtualClip>().Single(clip =>
                clip.GetFloatCurve(Binding("tail")).Evaluate(5) != 0);
            var curves = new[] { "tail", "start", "middle" }.Select(s => moving.GetFloatCurve(Binding(s))).ToArray();
            Assert.That(curves.Max(x => x.keys.Last().time), Is.EqualTo(6));
            foreach (float time in new[] { 0, .5f, 1, 1.75f, 2, 2.75f, 3, 3.125f, 4, 5.99f, 6, 7 })
            foreach (float alpha in new[] { 0f, .37f, 1f })
            {
                var raw = new[] { c, a, b }.Select(k => k.Evaluate(time) * alpha).ToArray();
                var poses = curves.Select(k => k.Evaluate(time) * alpha).ToArray();
                AssertSameSkin(mesh, output, raw, poses);
                if (time == 4 && alpha > 0) Assert.That(poses.Count(w => w != 0), Is.EqualTo(1));
            }
            renderer.sharedMesh = output;
            var again = new AnimationUsage();
            again.AddController(root.transform, root.transform, controller);
            Assert.That(PosePlan(again).HasChanges, Is.False);
        }

        [Test]
        public void CumulativeShape_FeedsTheOutputOfProportionalGroupingWithoutAnExtraPass()
        {
            var source = PoseInputs("first", "last", "same");
            var start = ProportionalClip("Start", ("first", 100), ("last", 0), ("same", 0));
            var full = ProportionalClip("Full", ("first", 100), ("last", 100), ("same", 100));
            var (usage, controller) = Usage(start, full, Clip("first", "last", "same"));
            var plan = PosePlan(usage);
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Poses.Count, Is.EqualTo(2));
            var output = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            plan.RewriteCurves();
            var clips = controller.AllReachableNodes().OfType<VirtualClip>().ToArray();
            var merged = clips.Single(clip => clip.Name == "Full");
            Assert.That(merged.GetFloatCurve(Binding("first")).Evaluate(0), Is.Zero);
            Assert.That(merged.GetFloatCurve(Binding(plan.Groups[0].Name)).Evaluate(0), Is.EqualTo(100));
            Assert.That(output.blendShapeCount, Is.EqualTo(2));
            AssertSameSkin(source, output, new[] { 45f, 45, 45 }, new[] { 0f, 45 });
            AssertSameSkin(source, output, new[] { 100f, 65, 65 }, new[] { 35f, 65 });
        }

        [Test]
        public void CumulativeShape_StopsBeforeLargePosesCanAmplifyTinyWeights()
        {
            var mesh = Mesh();
            Frame(mesh, "a", 100, Vector3.up * .3f);
            Frame(mesh, "b", 100, Vector3.up * 2);
            Frame(mesh, "c", 100, Vector3.up * .3f);
            Frame(mesh, "d", 100, Vector3.up * .2f);
            renderer.sharedMesh = mesh;
            var clips = Enumerable.Range(1, 4).Select(i => ProportionalClip("State " + i,
                ("a", 100), ("b", i >= 2 ? 100 : 0), ("c", i >= 3 ? 100 : 0), ("d", i >= 4 ? 100 : 0))).ToArray();
            var (usage, controller) = Usage(clips);
            var plan = PosePlan(usage);
            Assert.That(plan.Poses.Count, Is.EqualTo(4));
            var output = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            plan.RewriteCurves();
            var final = controller.AllReachableNodes().OfType<VirtualClip>().Single(u => u.Name == "State 4");
            Assert.That(final.GetFloatCurve(Binding("b")).Evaluate(0), Is.EqualTo(100));
            Assert.That(final.GetFloatCurve(Binding("c")).Evaluate(0), Is.Zero);
            AssertSameSkin(mesh, output, new[] { 100, 100, 99.99994f, 90 }, new[] { 0, 100, 9.99994f, 90 });
        }

        [Test]
        public void CumulativeShape_CannotTurnDisjointEditsIntoDenseFrameBuffers()
        {
            var mesh = Mesh();
            mesh.AddBlendShapeFrame("a", 100, new[] { Vector3.up * .1f, Vector3.zero, Vector3.zero }, null, null);
            mesh.AddBlendShapeFrame("b", 100, new[] { Vector3.zero, Vector3.up * .1f, Vector3.zero }, null, null);
            renderer.sharedMesh = mesh;
            var plan = PosePlan(Usage(ProportionalClip("A", ("a", 100), ("b", 0)),
                ProportionalClip("AB", ("a", 100), ("b", 100))).usage);
            Assert.That(plan.HasChanges, Is.False);
        }

        [TestCase("disabled")] [TestCase("strictShape")] [TestCase("strictCurve")] [TestCase("regroup")]
        [TestCase("reader")] [TestCase("protect")] [TestCase("coverage")] [TestCase("default")]
        [TestCase("wd")] [TestCase("amplify")] [TestCase("additive")] [TestCase("feedback")]
        [TestCase("readOnly")] [TestCase("noCommonPlateau")] [TestCase("crossing")]
        [TestCase("weighted")] [TestCase("movingJump")] [TestCase("nonlinear")]
        public void CumulativeShape_KeepsUnprovedSequences(string reason)
        {
            var mesh = PoseInputs("a", "b");
            if (reason == "nonlinear")
            {
                Frame(mesh, "b", 200, Vector3.down);
                renderer.sharedMesh = mesh;
            }
            if (reason == "default") renderer.SetBlendShapeWeight(1, 1);
            var clip = ProportionalClip("First", ("a", 75), ("b", 25));
            var same = ProportionalClip("Same", ("a", 100), ("b", reason == "noCommonPlateau" ? 90 : 100));
            if (reason == "coverage") AnimationUtility.SetEditorCurve(clip, Binding("b"), null);
            if (reason == "crossing")
            {
                // Ordered at both keys, reversed in the interior.
                AnimationUtility.SetEditorCurve(clip, Binding("a"), AnimationCurve.Constant(0, 1, 50));
                AnimationUtility.SetEditorCurve(clip, Binding("b"), new AnimationCurve(
                    new Keyframe(0, 40, 0, 120), new Keyframe(1, 40, -120, 0)));
            }
            if (reason == "weighted")
                AnimationUtility.SetEditorCurve(clip, Binding("b"), new AnimationCurve(
                    new Keyframe(0, 10, 0, 10, .3f, .4f), new Keyframe(1, 20, 10, 0)));
            if (reason == "movingJump")
            {
                AnimationUtility.SetEditorCurve(clip, Binding("a"), AnimationCurve.Linear(0, 60, 1, 100));
                AnimationUtility.SetEditorCurve(clip, Binding("b"), new AnimationCurve(
                    new Keyframe(0, 10, 0, float.PositiveInfinity), new Keyframe(1, 20)));
            }
            var usage = Usage(clip, same).usage;
            foreach (var use in usage.Get(renderer, "b"))
            {
                use.UnnormalizedDirect = reason == "amplify"; use.Additive = reason == "additive";
                use.AmplifiesRetainedValue = reason == "feedback"; use.ReadOnly = reason == "readOnly";
                if (reason == "wd") use.DefaultContexts.Add(7777);
            }
            var plan = PosePlan(usage, reason != "disabled", false, reason != "strictShape",
                reason != "strictCurve", reason == "regroup", reason == "reader", reason == "protect" ? "b" : "unused");
            Assert.That(plan.Poses, Is.Empty);
            Assert.That(plan.HasChanges, Is.False);
        }
    }
}
