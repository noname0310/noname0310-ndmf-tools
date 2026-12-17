using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private void AddPiecewiseInputs()
        {
            var mesh = Mesh();
            Frame(mesh, "a", 50, Vector3.right * .2f);
            Frame(mesh, "a", 100, Vector3.up * .15f);
            Frame(mesh, "b", 15, Vector3.back * .12f);
            Frame(mesh, "b", 50, Vector3.left * .4f);
            renderer.sharedMesh = mesh;
        }

        private void AssertSameSkin(Mesh source, Mesh output, float[] before, float[] after, float tolerance = 2e-6f)
        {
            var baked = Track(new Mesh());
            void Bake(Mesh mesh, float[] weights)
            {
                renderer.sharedMesh = mesh;
                for (int i = 0; i < weights.Length; i++) renderer.SetBlendShapeWeight(i, weights[i]);
                renderer.BakeMesh(baked);
            }

            Bake(source, before);
            var points = baked.vertices; var normals = baked.normals; var tangents = baked.tangents;
            Bake(output, after);
            var result = baked.vertices; var resultNormals = baked.normals; var resultTangents = baked.tangents;
            for (int v = 0; v < points.Length; v++)
            {
                Assert.That((points[v] - result[v]).magnitude, Is.LessThan(tolerance), "position at " + after[0]);
                Assert.That((normals[v] - resultNormals[v]).magnitude, Is.LessThan(tolerance), "normal at " + after[0]);
                Assert.That((tangents[v] - resultTangents[v]).magnitude, Is.LessThan(tolerance), "tangent at " + after[0]);
            }
        }

        [TestCase(false)] [TestCase(true)]
        public void PiecewiseProportional_MapsAllBreakpointsAndRewritesTheSameSignal(bool restored)
        {
            AddPiecewiseInputs();
            if (restored) { renderer.SetBlendShapeWeight(0, 100); renderer.SetBlendShapeWeight(1, 50); }
            var rise = Clip("a", "b");
            AnimationUtility.SetEditorCurve(rise, Binding("a"), AnimationCurve.EaseInOut(0, 0, 1, 100));
            AnimationUtility.SetEditorCurve(rise, Binding("b"), AnimationCurve.EaseInOut(0, 0, 1, 50));
            var usage = Usage(rise, Clip("a", "b")).usage;
            var use = usage.Get(renderer, "a").First(u => u.Curve.Evaluate(1) > 0);
            var plan = ProportionalPlan(usage);
            var group = plan.Groups.Single();
            var mesh = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            Assert.That(mesh.blendShapeCount, Is.EqualTo(1));
            Assert.That(Enumerable.Range(0, mesh.GetBlendShapeFrameCount(0)).Select(i =>
                mesh.GetBlendShapeFrameWeight(0, i)), Is.EqualTo(new[] { 30f, 50, 100 }));
            MeshOptimization.Apply(plan, mesh);
            plan.RewriteCurves();
            Assert.That(renderer.GetBlendShapeWeight(0), Is.EqualTo(restored ? 100f : 0));
            Assert.That(use.Clip.GetFloatCurve(Binding("a")), Is.Null);
            Assert.That(use.Clip.GetFloatCurve(Binding("b")), Is.Null);
            var curve = use.Clip.GetFloatCurve(Binding(group.Name));
            foreach (float w in new[] { 0, .0001f, .00010001f, .0002f, .00020001f, .001f, 5, 29.99f, 30, 30.01f, 47, 50, 50.01f, 81, 99.99f, 100 })
                AssertSameSkin(plan.Source, mesh, new[] { w, w / 2 }, new[] { w });
            for (int i = 0; i <= 20; i++)
                Assert.That(curve.Evaluate(i / 20f), Is.EqualTo(use.Curve.Evaluate(i / 20f)).Within(.0001f));
        }

        [TestCase(false)] [TestCase(true)]
        public void PiecewiseProportional_RetainsSteepRescaledFramesAtTheActivityCutoff(bool restored)
        {
            var mesh = Mesh();
            Frame(mesh, "a", 50, Vector3.right * .2f);
            Frame(mesh, "a", 100, Vector3.up * .15f);
            Frame(mesh, "b", 15, Vector3.back * .5f);
            Frame(mesh, "b", 50, Vector3.left * .4f);
            renderer.sharedMesh = mesh;
            if (restored) { renderer.SetBlendShapeWeight(0, 100); renderer.SetBlendShapeWeight(1, 50); }
            var usage = Usage(ProportionalClip("On", ("a", 100), ("b", 50)), Clip("a", "b")).usage;
            Assert.That(ProportionalPlan(usage).Groups, Is.Empty);
        }

        [TestCase("position", true)] [TestCase("normal", true)] [TestCase("tangent", true)]
        [TestCase("position", false)]
        public void PiecewiseProportional_AccumulatesCutoffErrorOnlyForOverlappingRows(string attribute, bool overlap)
        {
            var mesh = Mesh();
            Frame(mesh, "a", 50, Vector3.up * .1f);
            Frame(mesh, "a", 100, Vector3.up * .2f);
            foreach (string name in new[] { "b", "c" })
            {
                var values = new Vector3[mesh.vertexCount];
                values[name == "b" || overlap ? 0 : 1] = Vector3.forward * .16f;
                var zero = new Vector3[mesh.vertexCount];
                foreach (float w in new[] { 25f, 50f })
                    mesh.AddBlendShapeFrame(name, w, attribute == "position" ? values : zero,
                        attribute == "normal" ? values : zero, attribute == "tangent" ? values : zero);
            }
            renderer.sharedMesh = mesh;
            var on = ProportionalClip("On", ("a", 100), ("b", 50), ("c", 50));
            var group = ProportionalPlan(Usage(on, Clip("a", "b", "c")).usage).Groups.Single();
            Assert.That(group.Inputs.Count, Is.EqualTo(overlap ? 2 : 3));
            if (overlap) Assert.That(group.Inputs.Select(i => i.Name), Is.EquivalentTo(new[] { "b", "c" }));
        }

        [TestCase(0, 0)]
        [TestCase(20, 20)]
        [TestCase(20, 30)]
        public void PiecewiseProportional_PreservesTheLastIntervalForRawTracks(int left, int right)
        {
            var mesh = Mesh();
            if (left > 0) Frame(mesh, "a", left, Vector3.up * .12f);
            Frame(mesh, "a", 50, Vector3.back * .25f);
            if (right > 0) Frame(mesh, "b", right, Vector3.right * .09f);
            Frame(mesh, "b", 50, Vector3.up * .15f);
            renderer.sharedMesh = mesh;
            var usage = Usage(ProportionalClip("On", ("a", 100), ("b", 100)), Clip("a", "b")).usage;
            var plan = ProportionalPlan(usage);
            if (left != right && !PlayerSettings.legacyClampBlendShapeWeights)
            {
                Assert.That(plan.HasChanges, Is.False);
                return;
            }

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            var output = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            if (left == right)
            {
                Assert.That(output.GetBlendShapeFrameCount(0), Is.EqualTo(mesh.GetBlendShapeFrameCount(0)));
                Assert.That(output.GetBlendShapeFrameWeight(0, output.GetBlendShapeFrameCount(0) - 1), Is.EqualTo(50));
            }
            foreach (float w in new[] { 0f, .0001f, .00011f, 15, 20, 30, 49.99f, 50, 50.01f, 75, 100 })
                AssertSameSkin(mesh, output, new[] { w, w }, new[] { w });
        }

        [Test]
        public void PiecewiseProportional_ZeroTerminalStillKeepsEffectiveInteriorAndEveryAttribute()
        {
            var source = Mesh();
            Frame(source, "a", 40, Vector3.up * .5f);
            Frame(source, "a", 100, Vector3.right);
            Frame(source, "b", 100, Vector3.left);
            renderer.sharedMesh = source;
            var usage = Usage(ProportionalClip("Both", ("a", 100), ("b", 100))).usage;
            var plan = OptimizationPlan.Create(renderer, usage, true, new HashSet<string>(), removeIneffective: true);
            var mesh = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(mesh.GetBlendShapeFrameCount(0), Is.EqualTo(2));
            foreach (float w in new[] { 0, 40, 60, 100 })
                AssertSameSkin(plan.Source, mesh, new[] { w, w }, new[] { w });
        }

        [TestCase(.0001f)] [TestCase(.00010001f)] [TestCase(70f)] [TestCase(100f)]
        public void PiecewiseProportional_FrozenSampleMatchesRendererAtBothLimits(float weight)
        {
            var mesh = Mesh();
            Frame(mesh, "x", 1, Vector3.up * .3f);
            Frame(mesh, "x", 60, Vector3.left * .2f);
            renderer.sharedMesh = mesh;
            renderer.SetBlendShapeWeight(0, weight);
            var plan = Plan(new AnimationUsage());
            Assert.That(plan.Frozen.Count, Is.EqualTo(1));
            var frozen = MeshOptimization.CreateRecipe(plan).Frozen;
            var baked = Track(new Mesh());
            renderer.BakeMesh(baked);
            var points = baked.vertices;
            var expected = mesh.vertices;
            for (int i = 0; i < points.Length; i++)
                Assert.That((points[i] - expected[i] - frozen.Vertices[i]).magnitude, Is.LessThan(1e-6f));
        }

        [Test]
        public void PiecewiseProportional_ClampsEachChannelAtItsOwnEndBeforeAdding()
        {
            var mesh = Mesh();
            Frame(mesh, "x", 20, Vector3.forward * .1f);
            Frame(mesh, "x", 60, Vector3.down * .2f);
            Frame(mesh, "y", 100, Vector3.left * .3f);
            renderer.sharedMesh = mesh;
            var plan = ProportionalPlan(Usage(ProportionalClip("Active", ("x", 100), ("y", 100))).usage);
            if (!PlayerSettings.legacyClampBlendShapeWeights)
            {
                Assert.That(plan.HasChanges, Is.False);
                return;
            }
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            var output = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            foreach (float w in new[] { 20, 40, 60, 60.1f, 80, 100 })
                AssertSameSkin(mesh, output, new[] { w, w }, new[] { w });
        }

        [Test]
        public void PiecewiseProportional_RejectsSparseExpansionWithoutLosingTheLinearMerge()
        {
            var mesh = Mesh("a", "b");
            foreach (float weight in new[] { 10f, 20, 30, 40, 50, 100 })
                mesh.AddBlendShapeFrame("c", weight, new[] { Vector3.up, Vector3.zero, Vector3.zero }, null, null);
            renderer.sharedMesh = mesh;
            var plan = ProportionalPlan(Usage(ProportionalClip("All", ("a", 100), ("b", 100), ("c", 100))).usage);
            Assert.That(plan.Groups.Single().Inputs.Select(x => x.Name), Is.EquivalentTo(new[] { "a", "b" }));
        }

        [TestCase("nonProportional")] [TestCase("strict")] [TestCase("direct")] [TestCase("protected")]
        [TestCase("amplifies")] [TestCase("coverage")] [TestCase("reader")] [TestCase("additive")]
        public void PiecewiseProportional_DoesNotRelaxExistingSafetyChecks(string reason)
        {
            AddPiecewiseInputs();
            var clips = new[] { ProportionalClip("On", ("a", 100), ("b", 50)),
                reason == "coverage" ? Clip("a") : reason == "nonProportional" ?
                    ProportionalClip("Half", ("a", 50), ("b", 30)) : Clip("a", "b") };
            var usage = Usage(clips).usage;
            foreach (var use in usage.Get(renderer, "b"))
            {
                use.AmplifiesRetainedValue = reason == "amplifies";
                use.UnnormalizedDirect = reason == "direct";
                use.Additive = reason == "additive";
            }
            var plan = OptimizationPlan.Create(renderer, usage, true,
                new HashSet<string> { reason == "protected" ? "b" : "unrelated" },
                observeAllVertices: reason == "reader", allowAnimationOutputRounding: reason != "strict");
            Assert.That(plan.Groups, Is.Empty);
        }
    }
}
