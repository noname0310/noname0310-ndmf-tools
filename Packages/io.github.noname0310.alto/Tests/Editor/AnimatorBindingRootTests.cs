using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Expressions;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private (Animator Animator, GameObject Model) BindingRig(bool nested)
        {
            var model = nested ? PolicyChild("Model") : root;
            var skeleton = PolicyChild("Armature", model.transform);
            PolicyChild("Hips", skeleton.transform);
            var animator = root.AddComponent<Animator>();
            animator.avatar = Track(AvatarBuilder.BuildGenericAvatar(model, ""));
            Assert.That(AnimatorBindingRoot.Refresh(animator), Is.SameAs(model.transform));
            return (animator, model);
        }

        [TestCase(false, false)] [TestCase(false, true)]
        [TestCase(true, false)] [TestCase(true, true)]
        public void BindingRootFindsAnimatedShapesWithoutRetainingUnusedShapes(bool nested, bool playableLayer)
        {
            var rig = BindingRig(nested);
            var body = PolicyChild("Body", rig.Model.transform).AddComponent<SkinnedMeshRenderer>();
            body.sharedMesh = Mesh("Animated", "Unused");
            body.SetBlendShapeWeight(1, 25);
            var clip = Track(new AnimationClip { name = "Blink" });
            var binding = Binding("Animated", "Body");
            AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Linear(0, 0, 1, 100));
            var native = Controller(clip);
            var controller = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(native);
            object owner = playableLayer ? VRCAvatarDescriptor.AnimLayerType.FX : rig.Animator;
            var entries = new Dictionary<object, VirtualAnimatorController> { [owner] = controller };
            var index = AvatarAnimationIndex.Create(root, entries, null);
            Assert.That(index.Bindings.Single().Targets, Is.EqualTo(new[] { body.transform }));
            Assert.That(index.Bindings.Single().Complete, Is.True);
            var usage = AnimationUsage.Collect(root, entries);
            var plan = OptimizationPlan.Create(body, usage, true, new HashSet<string>());
            Assert.That(plan.Frozen.Select(s => s.Name), Is.EqualTo(new[] { "Unused" }));

            var graph = PlayableGraph.Create("Binding root comparison");
            try
            {
                var motion = AnimationClipPlayable.Create(graph, clip);
                motion.SetApplyFootIK(false); motion.SetApplyPlayableIK(false);
                var output = AnimationPlayableOutput.Create(graph, "Output", rig.Animator);
                output.SetSourcePlayable(motion); motion.SetTime(.5); graph.Evaluate(0);
                Assert.That(body.GetBlendShapeWeight(0), Is.EqualTo(50).Within(.001));
            }
            finally { graph.Destroy(); }
        }

        [TestCase(false)] [TestCase(true)]
        public void BindingRootKeepsAnimatorAndTransformEmptyPathsDistinct(bool reverse)
        {
            var rig = BindingRig(true);
            var clip = Track(new AnimationClip());
            var parameter = EditorCurveBinding.FloatCurve("", typeof(Animator), "Signal");
            var transform = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalScale.x");
            foreach (var binding in reverse ? new[] { transform, parameter } : new[] { parameter, transform })
                AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Constant(0, 1, .25f));
            var controller = Controller(clip); controller.AddParameter("Signal", AnimatorControllerParameterType.Float);
            var virtualController = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var entries = new Dictionary<object, VirtualAnimatorController> { [rig.Animator] = virtualController };
            var index = AvatarAnimationIndex.Create(root, entries, null);
            Assert.That(index.Bindings.Single(b => b.Binding.type == typeof(Animator)).Objects(), Does.Contain(rig.Animator));
            Assert.That(index.Bindings.Single(b => b.Binding.type == typeof(Transform)).Targets,
                Is.EqualTo(new[] { rig.Model.transform }));
            var outputs = new ExpressionOutputUsage(root, entries, null);
            var motion = virtualController.AllReachableNodes().OfType<VirtualClip>().Single();
            Assert.That(outputs.IsObservable(motion, parameter), Is.True);
            Assert.That(outputs.IsObservable(motion, transform), Is.True);
            Assert.That(TransformMutationAnalysis.Create(root, index).Mutable, Does.Contain(rig.Model.transform));
        }

        [TestCase(false)] [TestCase(true)]
        public void BindingRootRebindDoesNotWriteDefaultsOrChangeActivation(bool inactive)
        {
            var rig = BindingRig(true);
            var target = PolicyChild("Lamp", rig.Model.transform).AddComponent<Light>(); target.intensity = 7;
            var clip = Track(new AnimationClip());
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Lamp", typeof(Light), "m_Intensity"),
                AnimationCurve.Constant(0, 1, 2));
            rig.Animator.runtimeAnimatorController = Controller(clip);
            root.SetActive(!inactive);
            Assert.That(AnimatorBindingRoot.Capture(root)[rig.Animator], Is.SameAs(rig.Model.transform));
            Assert.That(root.activeSelf, Is.EqualTo(!inactive));
            Assert.That(target.intensity, Is.EqualTo(7));
        }

        [Test]
        public void BindingRootRemovedAvatarRestoresOwnerSpace()
        {
            var rig = BindingRig(true);
            rig.Animator.avatar = null;
            Assert.That(AnimatorBindingRoot.For(root, rig.Animator).Root, Is.SameAs(root.transform));
            Assert.That(AnimatorBindingRoot.Capture(root)[rig.Animator], Is.SameAs(root.transform));
        }

        [TestCase(false)] [TestCase(true)]
        public void BindingRootUsesAvatarPathMapWithoutCapturingUnrelatedPaths(bool deleted)
        {
            var rig = BindingRig(true);
            var body = PolicyChild("New body", rig.Model.transform);
            var unrelated = PolicyChild("Body");
            var paths = new Dictionary<string, string> { ["Model"] = "Model", ["Model/Body"] = deleted ? null : "Model/New body", ["Body"] = "Body" };
            var binding = EditorCurveBinding.FloatCurve("Body", typeof(GameObject), "m_IsActive");
            var found = AnimatorBindingRoot.For(root, rig.Animator).Resolve(root.transform, binding, paths);
            Assert.That(found, Is.EquivalentTo(deleted ? Array.Empty<Transform>() : new[] { body.transform }));
            Assert.That(found.All(t => t != unrelated.transform), Is.True);
        }

        [TestCase(false)] [TestCase(true)]
        public void BindingRootNdmfSerializationRelocatesFromTheActualRoot(bool nested)
        {
            var rig = BindingRig(nested);
            var target = PolicyChild("Lamp", rig.Model.transform).AddComponent<Light>();
            GameObject decoy = nested ? PolicyChild("Lamp") : null;
            var clip = Track(new AnimationClip());
            var binding = EditorCurveBinding.FloatCurve("Lamp", typeof(Light), "m_Intensity");
            AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Linear(0, 2, 1, 4));
            rig.Animator.runtimeAnimatorController = Controller(clip);
            var context = new BuildContext(root, null);
            using (var lease = OptimizationSession.Acquire(context))
            {
                target.name = "Renamed lamp";
                if (decoy != null) decoy.name = "Unrelated lamp";
                var map = lease.Services.ObjectPathRemapper.GetVirtualToRealPathMap();
                var index = AvatarAnimationIndex.Create(root, lease.Services.ControllerContext.Controllers, map);
                Assert.That(index.Bindings.Single().Targets, Is.EqualTo(new[] { target.transform }));
            }
            var built = (AnimatorController)rig.Animator.runtimeAnimatorController; TrackControllerAssets(built);
            Assert.That(AnimationUtility.GetCurveBindings(built.animationClips.Single()).Single().path, Is.EqualTo("Renamed lamp"));
            Assert.That(AnimationUtility.GetCurveBindings(clip).Single().path, Is.EqualTo("Lamp"));
            Assert.That(AnimatorBindingRoot.Current(rig.Animator), Is.SameAs(rig.Model.transform));
        }

        [Test]
        public void BindingRootRemapsMasksAndObjectCurvesAcrossRepeatedBoundaries()
        {
            var rig = BindingRig(true);
            var target = PolicyChild("Surface", rig.Model.transform).AddComponent<SkinnedMeshRenderer>();
            var clip = Track(new AnimationClip());
            AnimationUtility.SetObjectReferenceCurve(clip,
                EditorCurveBinding.PPtrCurve("Surface", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = null } });
            var parameter = EditorCurveBinding.FloatCurve("", typeof(Animator), "Signal");
            AnimationUtility.SetEditorCurve(clip, parameter, AnimationCurve.Constant(0, 1, .5f));
            var native = Controller(clip); native.AddParameter("Signal", AnimatorControllerParameterType.Float);
            var mask = Track(new AvatarMask { transformCount = 2 });
            mask.SetTransformPath(0, ""); mask.SetTransformActive(0, true);
            mask.SetTransformPath(1, "Surface"); mask.SetTransformActive(1, true);
            var layers = native.layers; layers[0].avatarMask = mask; native.layers = layers;
            rig.Animator.runtimeAnimatorController = native;
            var context = new BuildContext(root, null);
            foreach (string name in new[] { "First", "Second" })
            {
                using (var lease = OptimizationSession.Acquire(context)) target.name = name;
                var built = (AnimatorController)rig.Animator.runtimeAnimatorController; TrackControllerAssets(built);
                var output = built.animationClips.Single();
                Assert.That(AnimationUtility.GetObjectReferenceCurveBindings(output).Single().path, Is.EqualTo(name));
                Assert.That(AnimationUtility.GetCurveBindings(output).Single().path, Is.Empty);
                var builtMask = Track(built.layers[0].avatarMask);
                Assert.That(Enumerable.Range(0, builtMask.transformCount).Select(builtMask.GetTransformPath),
                    Is.EquivalentTo(new[] { "", name }));
            }
        }

        [TestCase(false)] [TestCase(true)]
        public void BindingRootSharedSourceClipsRemapIndependently(bool deleteSecond)
        {
            var first = BindingRig(true);
            var firstLamp = PolicyChild("Lamp", first.Model.transform).AddComponent<Light>();
            var second = PolicyChild("Second").AddComponent<Animator>();
            var secondLamp = PolicyChild("Lamp", second.transform).AddComponent<Light>();
            var clip = Track(new AnimationClip());
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Lamp", typeof(Light), "m_Intensity"),
                AnimationCurve.Linear(0, 2, 1, 4));
            first.Animator.runtimeAnimatorController = second.runtimeAnimatorController = Controller(clip);
            var context = new BuildContext(root, null);
            using (var lease = OptimizationSession.Acquire(context))
            {
                firstLamp.name = "First light";
                if (deleteSecond) UnityEngine.Object.DestroyImmediate(secondLamp.gameObject);
                else secondLamp.name = "Second light";
            }
            foreach (var animator in new[] { first.Animator, second })
            {
                var built = (AnimatorController)animator.runtimeAnimatorController; TrackControllerAssets(built);
                var bindings = built.animationClips.SelectMany(AnimationUtility.GetCurveBindings).ToArray();
                if (animator == second && deleteSecond) Assert.That(bindings, Is.Empty);
                else Assert.That(bindings.Single().path, Is.EqualTo(animator == second ? "Second light" : "First light"));
            }
            Assert.That(AnimationUtility.GetCurveBindings(clip).Single().path, Is.EqualTo("Lamp"));
        }

        [Test]
        public void BindingRootSharedClipRecordsBothRealTargets()
        {
            var first = BindingRig(true);
            var firstBody = PolicyChild("Body", first.Model.transform).AddComponent<SkinnedMeshRenderer>();
            firstBody.sharedMesh = Mesh("Animated");
            var secondHost = PolicyChild("Second animator");
            var secondModel = PolicyChild("Second model", secondHost.transform);
            PolicyChild("Joint", PolicyChild("Armature", secondModel.transform).transform);
            var second = secondHost.AddComponent<Animator>();
            second.avatar = Track(AvatarBuilder.BuildGenericAvatar(secondModel, ""));
            AnimatorBindingRoot.Refresh(second);
            var secondBody = PolicyChild("Body", secondModel.transform).AddComponent<SkinnedMeshRenderer>();
            secondBody.sharedMesh = firstBody.sharedMesh;
            var clip = Track(new AnimationClip());
            AnimationUtility.SetEditorCurve(clip, Binding("Animated", "Body"), AnimationCurve.Linear(0, 0, 1, 100));
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip));
            var entries = new Dictionary<object, VirtualAnimatorController> { [first.Animator] = controller, [second] = controller };
            var index = AvatarAnimationIndex.Create(root, entries, null);
            Assert.That(index.Bindings.Single().Targets, Is.EquivalentTo(new[] { firstBody.transform, secondBody.transform }));
            Assert.That(index.Bindings.Single().Complete, Is.True);
            var usage = AnimationUsage.Collect(root, entries);
            Assert.That(usage.Get(firstBody, "Animated").Single().ReadOnly, Is.True);
            Assert.That(usage.Get(secondBody, "Animated").Single().ReadOnly, Is.True);
        }
    }
}
