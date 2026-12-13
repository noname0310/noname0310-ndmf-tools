using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private AnimationClip ProportionalClip(string name, params (string Name, float Weight)[] weights)
        {
            var clip = Track(new AnimationClip { name = name });
            foreach (var shape in weights)
                AnimationUtility.SetEditorCurve(clip, Binding(shape.Name), AnimationCurve.Constant(0, 1, shape.Weight));
            return clip;
        }

        private OptimizationPlan ProportionalPlan(AnimationUsage usage, bool rounding = true)
            => OptimizationPlan.Create(renderer, usage, true, new HashSet<string>(), allowAnimationOutputRounding: rounding);

        [Test]
        public void ProportionalBlendShapes_ZeroDefaultsUseTheWholeDeltaAndRestoreZero()
        {
            Mesh("a", "b", "other");
            renderer.SetBlendShapeWeight(0, 0);
            renderer.SetBlendShapeWeight(1, 0);
            renderer.SetBlendShapeWeight(2, 100);
            var on = ProportionalClip("On", ("a", 100), ("b", 100), ("other", 100));
            var (usage, controller) = Usage(Clip("a", "b", "other"), on);
            var plan = ProportionalPlan(usage, false);
            var group = plan.Groups.Single();
            Assert.That(group.Inputs.Select(s => s.Name), Is.EquivalentTo(new[] { "a", "b" }));
            var recipe = MeshOptimization.CreateRecipe(plan);
            Assert.That(recipe.Groups.Single().Vertices[0].x, Is.EqualTo(3).Within(1e-6));
            MeshOptimization.Apply(plan, Track(MeshOptimization.Generate(plan, recipe)));
            plan.RewriteCurves();
            Assert.That(renderer.GetBlendShapeWeight(renderer.sharedMesh.GetBlendShapeIndex(group.Name)), Is.Zero);
            foreach (var clip in controller.AllReachableNodes().OfType<VirtualClip>())
                Assert.That(clip.GetFloatCurve(Binding(group.Name)).Evaluate(0), Is.EqualTo(clip.Name == "On" ? 100 : 0));
        }

        [Test]
        public void ProportionalBlendShapes_ZeroDefaultsRespectStrictMorphArithmetic()
        {
            Mesh("a", "b");
            renderer.SetBlendShapeWeight(0, 0);
            renderer.SetBlendShapeWeight(1, 0);
            var (usage, _) = Usage(ProportionalClip("On", ("a", 100), ("b", 100)));
            var plan = OptimizationPlan.Create(renderer, usage, true, new HashSet<string>(),
                allowSmallNumericalDifferences: false);
            Assert.That(plan.Groups, Is.Empty);
        }

        [Test]
        public void ProportionalBlendShapes_RestoringDefaultsMergesEachIndependentSide()
        {
            Mesh("L1", "L2", "R1", "R2");
            for (int i = 0; i < 4; i++) renderer.SetBlendShapeWeight(i, i % 2 == 0 ? 17.5f : 35);
            var restore = ProportionalClip("Restore", ("L1", 17.5f), ("L2", 35), ("R1", 17.5f), ("R2", 35));
            var (usage, controller) = Usage(Clip("L1", "L2"), Clip("R1", "R2"), restore);
            var plan = ProportionalPlan(usage);
            Assert.That(plan.Groups.Count, Is.EqualTo(2));
            Assert.That(plan.Groups.Select(g => string.Join(",", g.Inputs.Select(s => s.Name))),
                Is.EquivalentTo(new[] { "L1,L2", "R1,R2" }));
            MeshOptimization.Apply(plan, Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan))));
            plan.RewriteCurves();
            var restored = controller.AllReachableNodes().OfType<VirtualClip>().Single(c => c.Name == "Restore");
            foreach (var group in plan.Groups)
            {
                Assert.That(renderer.GetBlendShapeWeight(renderer.sharedMesh.GetBlendShapeIndex(group.Name)), Is.EqualTo(100));
                Assert.That(restored.GetFloatCurve(Binding(group.Name)).Evaluate(0.5f), Is.EqualTo(100));
            }
            Assert.That(AnimationUtility.GetEditorCurve(restore, Binding("L1")).Evaluate(0), Is.EqualTo(17.5f));
        }

        [TestCase("value")] [TestCase("presence")] [TestCase("time")] [TestCase("wrap")]
        public void ProportionalBlendShapes_DifferentControlIsNotCombined(string difference)
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 40);
            var clip = ProportionalClip("Restore", ("a", 20), ("b", 40));
            if (difference == "value") AnimationUtility.SetEditorCurve(clip, Binding("b"), AnimationCurve.Constant(0, 1, 30));
            if (difference == "presence") AnimationUtility.SetEditorCurve(clip, Binding("b"), null);
            if (difference == "time" || difference == "wrap")
            {
                var a = AnimationCurve.Linear(0, 0, 1, 20);
                var b = AnimationCurve.Linear(0, 0, difference == "time" ? 2 : 1, 40);
                if (difference == "wrap") b.postWrapMode = WrapMode.PingPong;
                AnimationUtility.SetEditorCurve(clip, Binding("a"), a);
                AnimationUtility.SetEditorCurve(clip, Binding("b"), b);
            }
            var plan = ProportionalPlan(Usage(Clip("a", "b"), clip).usage);
            Assert.That(plan.Groups.All(g => g.Inputs.Count < 2), Is.True);
        }

        [TestCase("zero basis")] [TestCase("outside basis")] [TestCase("overshoot")]
        [TestCase("additive")] [TestCase("shared")] [TestCase("strict")]
        public void ProportionalBlendShapes_UnsupportedProofsRetainOriginalChannels(string restriction)
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 40);
            var clip = ProportionalClip("Restore", ("a", 20), ("b", 40));
            if (restriction == "zero basis") { renderer.SetBlendShapeWeight(0, 0); renderer.SetBlendShapeWeight(1, 0); }
            if (restriction == "outside basis")
            {
                AnimationUtility.SetEditorCurve(clip, Binding("a"), AnimationCurve.Constant(0, 1, 40));
                AnimationUtility.SetEditorCurve(clip, Binding("b"), AnimationCurve.Constant(0, 1, 80));
            }
            if (restriction == "overshoot")
                foreach (var shape in new[] { ("a", 20f), ("b", 40f) })
                    AnimationUtility.SetEditorCurve(clip, Binding(shape.Item1), new AnimationCurve(
                        new Keyframe(0, 0, 0, shape.Item2 * 8), new Keyframe(1, shape.Item2, -shape.Item2 * 8, 0)));
            var (usage, _) = Usage(Clip("a", "b"), clip);
            foreach (var name in new[] { "a", "b" }) foreach (var use in usage.Get(renderer, name))
            {
                use.Additive |= restriction == "additive";
                use.ReadOnly |= restriction == "shared";
            }
            var plan = ProportionalPlan(usage, restriction != "strict");
            Assert.That(plan.Groups, Is.Empty);
            Assert.That(plan.Frozen, Is.Empty);
            Assert.That(plan.Skipped, Is.Not.Empty);
        }

        [TestCase(false)] [TestCase(true)]
        public void ProportionalBlendShapes_DirectTreeAmplificationNeedsNormalization(bool normalized)
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 40);
            var restore = ProportionalClip("Restore", ("a", 20), ("b", 40));
            var reset = Clip("a", "b");
            var tree = Track(new BlendTree { blendType = BlendTreeType.Direct });
            tree.children = new[] { new ChildMotion { motion = restore, directBlendParameter = "P", timeScale = 1 },
                new ChildMotion { motion = restore, directBlendParameter = "Q", timeScale = 1 } };
            using (var serialized = new SerializedObject(tree))
            { serialized.FindProperty("m_NormalizedBlendValues").boolValue = normalized; serialized.ApplyModifiedPropertiesWithoutUndo(); }
            var controller = Controller(reset, restore); controller.layers[0].stateMachine.defaultState.motion = tree;
            var virtualController = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var usage = new AnimationUsage(); usage.AddController(root.transform, root.transform, virtualController);
            Assert.That(ProportionalPlan(usage).Groups.Count, Is.EqualTo(normalized ? 1 : 0));
        }

        [TestCase(false)] [TestCase(true)]
        public void ProportionalBlendShapes_MatchingCurvesPreserveWeightedInterpolation(bool weighted)
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 60);
            var clip = Clip("a", "b");
            foreach (var shape in new[] { ("a", 20f), ("b", 60f) })
            {
                var keys = new[] { new Keyframe(0, 0, 0, shape.Item2 / 2),
                    new Keyframe(1, shape.Item2, shape.Item2 / 2, 0) };
                if (weighted)
                    for (int i = 0; i < keys.Length; i++)
                    { keys[i].weightedMode = WeightedMode.Both; keys[i].inWeight = 0.25f; keys[i].outWeight = 0.25f; }
                AnimationUtility.SetEditorCurve(clip, Binding(shape.Item1), new AnimationCurve(keys)
                    { preWrapMode = WrapMode.Loop, postWrapMode = WrapMode.PingPong });
            }
            var (usage, controller) = Usage(clip); var plan = ProportionalPlan(usage);
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            var recipe = MeshOptimization.CreateRecipe(plan); plan.RewriteCurves();
            var output = controller.AllReachableNodes().OfType<VirtualClip>().Single().GetFloatCurve(Binding(plan.Groups[0].Name));
            var a = AnimationUtility.GetEditorCurve(clip, Binding("a")); var b = AnimationUtility.GetEditorCurve(clip, Binding("b"));
            for (int i = -20; i <= 60; i++)
            {
                float t = i / 20f;
                float expected = a.Evaluate(t) / 100 + 2 * b.Evaluate(t) / 100;
                Assert.That(recipe.Groups[0].Vertices[0].x * output.Evaluate(t) / 100,
                    Is.EqualTo(expected).Within(2e-6), "sample " + t);
            }
        }

        [Test]
        public void ProportionalBlendShapes_ConstantKeyLayoutsPreserveClipDuration()
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 40);
            var clip = ProportionalClip("Restore", ("a", 20), ("b", 40));
            AnimationUtility.SetEditorCurve(clip, Binding("b"), new AnimationCurve(new Keyframe(0, 40), new Keyframe(4, 40)));
            var (usage, controller) = Usage(Clip("a", "b"), clip); var plan = ProportionalPlan(usage);
            Assert.That(plan.Groups.Count, Is.EqualTo(1)); plan.RewriteCurves();
            var rewritten = controller.AllReachableNodes().OfType<VirtualClip>().Single(c => c.Name == "Restore");
            var curve = rewritten.GetFloatCurve(Binding(plan.Groups[0].Name));
            Assert.That(curve.keys.Last().time, Is.EqualTo(4));
            Assert.That(curve.Evaluate(3), Is.EqualTo(100));
        }

        [Test]
        public void ProportionalBlendShapes_IdenticalRawChannelsCanClampTogether()
        {
            Mesh("a", "b");
            var (usage, _) = Usage(ProportionalClip("Direct", ("a", 100), ("b", 100)));
            foreach (var shape in new[] { "a", "b" })
                foreach (var use in usage.Get(renderer, shape))
                {
                    use.UnnormalizedDirect = true;
                    use.AmplifiesRetainedValue = true;
                }
            var plan = ProportionalPlan(usage, false);
            Assert.That(plan.Groups.Single().DefaultWeight, Is.Zero);
            Assert.That(MeshOptimization.CreateRecipe(plan).Groups.Single().Vertices[0].x, Is.EqualTo(3));
        }

        [TestCase(true, 1f, false)] [TestCase(false, 1f, false)]
        [TestCase(true, 0.4f, false)] [TestCase(false, 0.4f, false)]
        [TestCase(true, 1f, true)] [TestCase(false, 1f, true)]
        public void ProportionalBlendShapes_PlayableTransitionsPreserveGeometry(bool writeDefaults, float layerWeight, bool partialDirect)
        {
            Mesh("a", "b"); renderer.SetBlendShapeWeight(0, 17.5f); renderer.SetBlendShapeWeight(1, 35);
            var reset = Clip("a", "b"); reset.name = "Reset";
            var restore = ProportionalClip("Restore", ("a", 17.5f), ("b", 35));
            var empty = Clip(); empty.name = "Empty";
            var controller = Controller(reset, restore, empty);
            var machine = controller.layers[0].stateMachine;
            machine.name = "Face";
            foreach (var child in machine.states) child.state.writeDefaultValues = writeDefaults;
            if (partialDirect)
            {
                var tree = Track(new BlendTree { blendType = BlendTreeType.Direct });
                tree.children = new[] { new ChildMotion { motion = reset, directBlendParameter = "P", timeScale = 1 },
                    new ChildMotion { motion = empty, directBlendParameter = "Q", timeScale = 1 } };
                using (var serialized = new SerializedObject(tree))
                { serialized.FindProperty("m_NormalizedBlendValues").boolValue = false; serialized.ApplyModifiedPropertiesWithoutUndo(); }
                machine.states.Single(s => s.state.name == "Reset").state.motion = tree;
                controller.parameters = new[] {
                    new AnimatorControllerParameter { name = "P", type = AnimatorControllerParameterType.Float, defaultFloat = 0.3f },
                    new AnimatorControllerParameter { name = "Q", type = AnimatorControllerParameterType.Float, defaultFloat = 2f } };
            }
            var baseline = Track(new AnimatorStateMachine { name = "Base" });
            baseline.states = new[] { new ChildAnimatorState { state = Track(new AnimatorState
                { name = "Baseline", motion = Clip(), writeDefaultValues = true }) } };
            baseline.defaultState = baseline.states[0].state;
            controller.layers = new[] { new AnimatorControllerLayer { name = "Base", defaultWeight = 1, stateMachine = baseline },
                new AnimatorControllerLayer { name = "Face", defaultWeight = layerWeight, stateMachine = machine } };
            var virtualController = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var usage = new AnimationUsage(); usage.AddController(root.transform, root.transform, virtualController);
            var plan = ProportionalPlan(usage);
            bool retained = !writeDefaults && partialDirect;
            Assert.That(plan.Groups.Count, Is.EqualTo(retained ? 0 : 1));
            var optimized = Track(new GameObject("Optimized")); SceneManager.MoveGameObjectToScene(optimized, scene);
            var skin = optimized.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
            if (retained)
                for (int i = 0; i < renderer.sharedMesh.blendShapeCount; i++)
                    skin.SetBlendShapeWeight(i, renderer.GetBlendShapeWeight(i));
            else skin.SetBlendShapeWeight(0, 100);
            plan.RewriteCurves();
            var animator = optimized.AddComponent<Animator>();
            var context = new BuildContext(optimized, null);
            var controllers = context.ActivateExtensionContextRecursive<VirtualControllerContext>();
            controllers.Controllers[animator] = virtualController; context.DeactivateExtensionContext<VirtualControllerContext>();
            var generated = (AnimatorController)animator.runtimeAnimatorController; TrackControllerAssets(generated);
            animator.runtimeAnimatorController = null; Object.DestroyImmediate(animator);
            var original = ProportionalSequence(root, renderer, controller);
            var actual = ProportionalSequence(optimized, skin, generated);
            Assert.That(original.Max() - original.Min(), Is.GreaterThan(0.1f), "The original controller must actually change the pose.");
            Assert.That(actual.Length, Is.EqualTo(original.Length));
            for (int i = 0; i < original.Length; i++)
                Assert.That(actual[i], Is.EqualTo(original[i]).Within(Analysis.NumericalEquivalence.Tolerance(original[i], actual[i])), "frame " + i);
        }

        private float[] ProportionalSequence(GameObject target, SkinnedMeshRenderer skin, AnimatorController controller)
        {
            var animator = target.AddComponent<Animator>(); animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            var graph = PlayableGraph.Create("Proportional BlendShape sequence");
            var baked = Track(new Mesh()); var output = new List<float>();
            try
            {
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var playable = AnimatorControllerPlayable.Create(graph, controller);
                var animation = AnimationPlayableOutput.Create(graph, "Face", animator); animation.SetSourcePlayable(playable);
                graph.Play();
                graph.Evaluate(0);
                int layer = Array.FindIndex(controller.layers, l => l.stateMachine.states.Any(s => s.state.name == "Restore"));
                Assert.That(layer, Is.GreaterThanOrEqualTo(0));
                foreach (string state in new[] { "Reset", "Restore", "Empty", "Reset", "Empty", "Restore" })
                {
                    string path = controller.layers[layer].name + "." + state;
                    Assert.That(playable.HasState(layer, Animator.StringToHash(path)), Is.True, path);
                    playable.CrossFadeInFixedTime(path, 0.1f, layer, 0);
                    for (int frame = 0; frame < 14; frame++)
                    { graph.Evaluate(1f / 60); skin.BakeMesh(baked); output.Add(baked.vertices[0].x); }
                }
            }
            finally { graph.Destroy(); Object.DestroyImmediate(animator); }
            return output.ToArray();
        }

        [Test]
        public void ProportionalBlendShapes_LegacyDisabledOptionMigrates()
        {
            var settings = root.AddComponent<ALTOTraceAndOptimizeBlendShapes>();
            settings.MergeProportionalBlendShapes = false;
            string path = "Assets/__ALTOProportionalMigration_" + Guid.NewGuid().ToString("N") + ".prefab";
            try
            {
                PrefabUtility.SaveAsPrefabAsset(root, path);
                string text = System.IO.File.ReadAllText(path);
                Assert.That(text, Does.Contain("MergeProportionalBlendShapes: 0"));
                System.IO.File.WriteAllText(path, text.Replace("MergeProportionalBlendShapes:", "OptimizeZeroResetAnimations:"));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var loaded = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<ALTOTraceAndOptimizeBlendShapes>();
                Assert.That(loaded.MergeProportionalBlendShapes, Is.False);
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        [TestCase(false)] [TestCase(true)]
        public void ProportionalBlendShapes_CancellingRestoredGroupsRespectIneffectiveRemoval(bool remove)
        {
            var mesh = Mesh(); Frame(mesh, "a", 100, Vector3.right * 2); Frame(mesh, "b", 100, Vector3.left);
            renderer.SetBlendShapeWeight(0, 20); renderer.SetBlendShapeWeight(1, 40);
            var (usage, controller) = Usage(Clip("a", "b"), ProportionalClip("Restore", ("a", 20), ("b", 40)));
            var plan = OptimizationPlan.Create(renderer, usage, true, new HashSet<string>(),
                removeIneffective: remove, allowAnimationOutputRounding: true);
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            var recipe = MeshOptimization.CreateRecipe(plan);
            Assert.That(plan.Groups.Count, Is.EqualTo(remove ? 0 : 1));
            Assert.That(plan.Ineffective.Count, Is.EqualTo(remove ? 2 : 0));
            var output = Track(MeshOptimization.Generate(plan, recipe)); plan.RewriteCurves();
            Assert.That(output.blendShapeCount, Is.EqualTo(remove ? 0 : 1));
            foreach (var clip in controller.AllReachableNodes().OfType<VirtualClip>())
            {
                Assert.That(clip.GetFloatCurveBindings().Count(b => b.propertyName.StartsWith("blendShape.")), Is.EqualTo(remove ? 0 : 1));
                Assert.That(Analysis.MotionAnalysis.EndTime(clip), Is.EqualTo(1));
            }
        }
    }
}
