using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Expressions;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private AnimatorControllerLayer EmptyLayer(string name, bool defaults = true, AnimationClip clip = null)
        {
            var machine = Track(new AnimatorStateMachine { name = name });
            var state = Track(new AnimatorState { name = name, writeDefaultValues = defaults, motion = clip ?? Clip() });
            machine.states = new[] { new ChildAnimatorState { state = state } }; machine.defaultState = state;
            return new AnimatorControllerLayer { name = name, defaultWeight = 1, stateMachine = machine };
        }

        private AnimatorOptimizationReport RemoveEmptyLayers(VirtualAnimatorController controller,
            IDictionary<object, VirtualAnimatorController> entries = null)
        {
            var all = entries ?? new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            var outputs = new ExpressionOutputUsage(root, all, null);
            var report = new AnimatorOptimizationReport();
            var controllers = all.Values.Distinct().ToArray();
            UnusedLayers.Apply(controllers, report, outputs.IsObservable, all, AnimatorReachability.Analyze(root, controllers));
            return report;
        }

        [Test]
        public void UnusedLayerAndStateLogicPreserveDirectMaterialRestoration(
            [Values(false, true)] bool defaults, [Values(0f, .4f, 1f)] float weight,
            [Values(false, true)] bool above, [Values("Empty", "StateMachine", "DeadParameter")] string kind)
        {
            Mesh("Unused");
            var material = Track(new Material(Shader.Find("Standard")));
            material.SetColor("_Color", new Color(.2f, .3f, .4f, .5f)); renderer.sharedMaterial = material;
            var clip = Clip();
            foreach (char channel in "rgba")
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(SkinnedMeshRenderer), "material._Color." + channel),
                    AnimationCurve.Constant(0, 0, .8f));
            var source = TreeController(("Toggle", clip));
            source.layers[0].stateMachine.defaultState.writeDefaultValues = true;
            var writer = source.layers[0];
            var basis = EmptyLayer("Base");
            var candidate = EmptyLayer("Candidate", defaults); candidate.defaultWeight = weight;
            if (kind == "StateMachine")
            {
                source.AddParameter("UnusedGate", AnimatorControllerParameterType.Bool);
                var second = Track(candidate.stateMachine.AddState("Other empty state"));
                second.motion = Clip(); second.writeDefaultValues = defaults;
                Edge(candidate.stateMachine.defaultState, second, "UnusedGate", 0, AnimatorConditionMode.If);
                Edge(second, candidate.stateMachine.defaultState, "UnusedGate", 0, AnimatorConditionMode.IfNot);
            }
            if (kind == "DeadParameter")
            {
                source.AddParameter("DeadOutput", AnimatorControllerParameterType.Float);
                candidate.stateMachine.defaultState.motion = StaticCurve(ParameterBinding("DeadOutput"), 1);
            }
            source.layers = above ? new[] { basis, writer, candidate } : new[] { basis, candidate, writer };
            var expected = SampleTransportMaterial(source);
            Assert.That(Vector4.Distance(expected[0], expected[40]), Is.GreaterThan(.1f));
            var optimized = OptimizeDefaultTree(source, new[] { "Toggle" });
            if (kind == "StateMachine") Assert.That(optimized.report.StateMachines, Is.EqualTo(1));
            if (kind == "DeadParameter") Assert.That(optimized.report.ParameterCurves, Is.EqualTo(1));
            Assert.That(RemoveEmptyLayers(optimized.controller).Layers, Is.EqualTo(defaults || weight == 0 ? 1 : 0));
            var actual = SampleTransportMaterial(CommitAnimator(optimized.controller, root));
            for (int i = 0; i < expected.Length; i++)
                Assert.That(Vector4.Distance(actual[i], expected[i]), Is.LessThan(1e-5),
                    "Removing unused logic changed another layer's material defaults at frame " + i);
        }

        [Test]
        public void EmptyOverrideLayerPreservesNativeOutputs(
            [Values(false, true)] bool defaults, [Values(false, true)] bool above,
            [Values(false, true)] bool missingBinding, [Values(false, true)] bool writerDefaults,
            [Values("BlendShape", "Transform", "Material")] string output,
            [Values(false, true)] bool additiveWriter, [Values(.35f, 1f)] float emptyWeight)
        {
            Mesh("a");
            var clip = StaticCurve(Binding("a"), 70);
            Material initial = null, animated = null;
            if (output == "Transform") clip = StaticCurve(EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalScale.x"), 3);
            if (output == "Material")
            {
                initial = Track(new Material(Shader.Find("Hidden/InternalErrorShader")));
                animated = Track(new Material(initial)); renderer.sharedMaterial = initial; clip = Clip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = animated } });
            }
            var source = Controller(Clip()); source.layers[0].stateMachine.defaultState.writeDefaultValues = false;
            source.AddParameter("Gate", AnimatorControllerParameterType.Float);
            var writer = EmptyLayer("Writer", writerDefaults, clip);
            writer.blendingMode = additiveWriter ? AnimatorLayerBlendingMode.Additive : AnimatorLayerBlendingMode.Override;
            var other = Track(writer.stateMachine.AddState("Unwritten")); other.motion = Clip(); other.writeDefaultValues = writerDefaults;
            Edge(writer.stateMachine.defaultState, other, "Gate", .5f, AnimatorConditionMode.Greater).duration = .1f;
            Edge(other, writer.stateMachine.defaultState, "Gate", .5f, AnimatorConditionMode.Less).duration = .1f;
            var empty = Clip();
            if (missingBinding) AnimationUtility.SetEditorCurve(empty,
                EditorCurveBinding.FloatCurve("Absent", typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1, 0));
            var candidate = EmptyLayer("Candidate", defaults, empty);
            candidate.defaultWeight = emptyWeight;
            source.layers = source.layers.Concat(above ? new[] { writer, candidate } : new[] { candidate, writer }).ToArray();
            float Sample() => output == "Transform" ? root.transform.localScale.x : output == "Material" ?
                renderer.sharedMaterial == animated ? 1 : 0 : renderer.GetBlendShapeWeight(0);
            root.transform.localScale = Vector3.one;
            var expected = SampleFrozen(source, (p, i) => p.SetFloat("Gate", (i / 20) % 2), 80, Sample);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(source);
            var result = RemoveEmptyLayers(controller);
            Assert.That(result.Layers, Is.EqualTo(defaults ? 1 : 0));
            root.transform.localScale = Vector3.one; if (initial != null) renderer.sharedMaterial = initial;
            var actual = SampleFrozen(CommitAnimator(controller, root), (p, i) => p.SetFloat("Gate", (i / 20) % 2), 80, Sample);
            Assert.That(actual, Is.EqualTo(expected).Within(1e-5));
            Assert.That(RemoveEmptyLayers(controller).Layers, Is.Zero);
            Assert.That(source.layers.Length, Is.EqualTo(3));
        }

        [TestCase("Additive")] [TestCase("Mask")] [TestCase("Event")] [TestCase("Behaviour")]
        [TestCase("Null")] [TestCase("Transition")] [TestCase("Output")] [TestCase("SyncedTarget")]
        [TestCase("OwnControl")]
        public void EmptyLayerKeepsUnprovenOrReferencedCases(string reason)
        {
            Mesh("a"); var source = Controller(Clip());
            var empty = EmptyLayer("Candidate");
            if (reason == "Additive") empty.blendingMode = AnimatorLayerBlendingMode.Additive;
            if (reason == "Mask") empty.avatarMask = Track(new AvatarMask());
            if (reason == "Event") AnimationUtility.SetAnimationEvents((AnimationClip)empty.stateMachine.defaultState.motion,
                new[] { new AnimationEvent { functionName = "Observe" } });
            if (reason == "Behaviour") Track(empty.stateMachine.defaultState.AddStateMachineBehaviour<VRCAnimatorTrackingControl>());
            if (reason == "Null") empty.stateMachine.defaultState.motion = null;
            if (reason == "Transition") Track(empty.stateMachine.defaultState.AddTransition(empty.stateMachine.defaultState));
            if (reason == "Output") empty.stateMachine.defaultState.motion = StaticCurve(Binding("a"), 50);
            source.layers = source.layers.Concat(new[] { empty }).ToArray();
            if (reason == "SyncedTarget")
            {
                var follower = EmptyLayer("Synced"); follower.syncedLayerIndex = 1;
                source.layers = source.layers.Concat(new[] { follower }).ToArray();
            }
            if (reason == "OwnControl")
            {
                var control = Track(source.layers[0].stateMachine.defaultState.AddStateMachineBehaviour<VRCAnimatorLayerControl>());
                control.playable = VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 1;
            }
            var controller = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(source, VRCAvatarDescriptor.AnimLayerType.FX);
            Assert.That(RemoveEmptyLayers(controller).Layers, Is.Zero);
        }

        [TestCase(false)] [TestCase(true)]
        public void EmptyLayerRemovalPreservesNativeSameAndCrossPlayableLayerControls(bool crossPlayable)
        {
            Mesh("a"); var fx = Controller(StaticCurve(Binding("a"), 20));
            fx.layers = fx.layers.Concat(new[] { EmptyLayer("Before target"), EmptyLayer("Target", true, StaticCurve(Binding("a"), 40)), EmptyLayer("After target") }).ToArray();
            var action = Controller(Clip());
            var owner = crossPlayable ? action : fx;
            var control = Track(owner.layers[0].stateMachine.defaultState.AddStateMachineBehaviour<VRCAnimatorLayerControl>());
            control.playable = VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 2;
            root.AddComponent<Animator>(); var descriptor = root.AddComponent<VRCAvatarDescriptor>();
            descriptor.customizeAnimationLayers = true; descriptor.specialAnimationLayers = Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            descriptor.baseAnimationLayers = new[] {
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.FX, animatorController = fx },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Action, animatorController = action }
            };
            var context = new BuildContext(root, null); var current = new VirtualControllerContext(); current.OnActivate(context);
            var entries = current.Controllers.ToDictionary(e => e.Key, e => e.Value);
            var result = RemoveEmptyLayers(entries[VRCAvatarDescriptor.AnimLayerType.FX], entries);
            Assert.That(result.Layers, Is.EqualTo(crossPlayable ? 1 : 2));
            current.OnDeactivate(context);
            var builtFx = (AnimatorController)descriptor.baseAnimationLayers[0].animatorController;
            var builtOwner = (AnimatorController)descriptor.baseAnimationLayers[crossPlayable ? 1 : 0].animatorController;
            TrackControllerAssets(builtFx); TrackControllerAssets(builtOwner);
            var targetIndex = builtOwner.layers[0].stateMachine.defaultState.behaviours.OfType<VRCAnimatorLayerControl>().Single().layer;
            Assert.That(builtFx.layers[targetIndex].name, Is.EqualTo("Target"));
            Assert.That(targetIndex, Is.EqualTo(crossPlayable ? 2 : 1));
            Assert.That(control.layer, Is.EqualTo(2)); Assert.That(fx.layers.Length, Is.EqualTo(4));
        }

        [Test]
        public void PermanentlyZeroLayerPreservesNativeDefaultWriteCoverage(
            [Values(false, true)] bool defaults, [Values(false, true)] bool above,
            [Values(false, true)] bool nullMotion, [Values("BlendShape", "Transform", "Material")] string output)
        {
            Mesh("a");
            var binding = output == "Transform" ? EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalScale.x") : Binding("a");
            var writerClip = StaticCurve(binding, output == "Transform" ? 3 : 70);
            var unreachableClip = StaticCurve(binding, output == "Transform" ? 5 : 100);
            Material initial = null, animated = null;
            if (output == "Material")
            {
                initial = Track(new Material(Shader.Find("Hidden/InternalErrorShader")));
                animated = Track(new Material(initial)); renderer.sharedMaterial = initial;
                writerClip = Clip(); unreachableClip = Clip();
                binding = EditorCurveBinding.PPtrCurve("", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");
                AnimationUtility.SetObjectReferenceCurve(writerClip, binding, new[] { new ObjectReferenceKeyframe { value = animated } });
                AnimationUtility.SetObjectReferenceCurve(unreachableClip, binding, new[] { new ObjectReferenceKeyframe { value = initial } });
            }
            var source = Controller(Clip());
            source.layers[0].stateMachine.defaultState.writeDefaultValues = false;
            source.AddParameter("Gate", AnimatorControllerParameterType.Float);
            var writer = EmptyLayer("Writer", false, writerClip);
            var unwritten = Track(writer.stateMachine.AddState("Unwritten")); unwritten.motion = Clip(); unwritten.writeDefaultValues = false;
            Edge(writer.stateMachine.defaultState, unwritten, "Gate", .5f, AnimatorConditionMode.Greater).duration = .1f;
            Edge(unwritten, writer.stateMachine.defaultState, "Gate", .5f, AnimatorConditionMode.Less).duration = .1f;
            var candidate = EmptyLayer("Zero", defaults); candidate.defaultWeight = 0;
            if (nullMotion) candidate.stateMachine.defaultState.motion = null;
            var unreachable = Track(candidate.stateMachine.AddState("Unreachable")); unreachable.motion = unreachableClip;
            unreachable.writeDefaultValues = defaults;
            source.layers = source.layers.Concat(above ? new[] { writer, candidate } : new[] { candidate, writer }).ToArray();
            float Sample() => output == "Transform" ? root.transform.localScale.x : output == "Material" ?
                renderer.sharedMaterial == animated ? 1 : 0 : renderer.GetBlendShapeWeight(0);
            var expected = SampleFrozen(source, (p, i) => p.SetFloat("Gate", (i / 20) % 2), 80, Sample);
            var controller = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(source, VRCAvatarDescriptor.AnimLayerType.FX);
            Assert.That(RemoveEmptyLayers(controller).Layers, Is.EqualTo(1));
            root.transform.localScale = Vector3.one; renderer.SetBlendShapeWeight(0, 0);
            if (initial != null) renderer.sharedMaterial = initial;
            var actual = SampleFrozen(CommitAnimator(controller, root), (p, i) => p.SetFloat("Gate", (i / 20) % 2), 80, Sample);
            Assert.That(actual, Is.EqualTo(expected).Within(1e-5));
            Assert.That(RemoveEmptyLayers(controller).Layers, Is.Zero);
        }

        [TestCase("SelfZero", true)] [TestCase("UnreachableSelfEnable", true)]
        [TestCase("SelfEnable", false)] [TestCase("Driver", false)] [TestCase("Tracking", false)]
        [TestCase("MachineDriver", false)] [TestCase("ExternalZero", false)] [TestCase("CrossEnable", false)]
        [TestCase("ParameterCurve", false)] [TestCase("Event", false)] [TestCase("IK", false)]
        [TestCase("SharedControl", false)] [TestCase("Synced", false)] [TestCase("Unknown", false)]
        public void PermanentlyZeroLayerKeepsRuntimeEffectsAndAddressedTargets(string reason, bool removable)
        {
            Mesh("a"); var source = Controller(Clip());
            var candidate = EmptyLayer("Zero", false); candidate.defaultWeight = 0;
            var state = candidate.stateMachine.defaultState;
            VRCAnimatorLayerControl Control(AnimatorState owner, float weight)
            {
                var control = Track(owner.AddStateMachineBehaviour<VRCAnimatorLayerControl>());
                control.playable = VRC_AnimatorLayerControl.BlendableLayer.FX;
                control.layer = 1; control.goalWeight = weight; control.blendDuration = 0;
                return control;
            }
            if (reason == "SelfZero" || reason == "UnreachableSelfEnable" || reason == "SharedControl") Control(state, 0);
            if (reason == "SelfEnable") Control(state, 1);
            if (reason == "ExternalZero") Control(source.layers[0].stateMachine.defaultState, 0);
            if (reason == "SharedControl") source.layers[0].stateMachine.defaultState.behaviours = state.behaviours;
            if (reason == "UnreachableSelfEnable")
            {
                var hidden = Track(candidate.stateMachine.AddState("Unreachable")); hidden.motion = StaticCurve(Binding("a"), 100);
                Control(hidden, 1); Track(hidden.AddStateMachineBehaviour<VRCAnimatorTrackingControl>());
            }
            if (reason == "Driver") Driver(state, "Output", 1);
            if (reason == "Tracking") Track(state.AddStateMachineBehaviour<VRCAnimatorTrackingControl>());
            if (reason == "MachineDriver") Track(candidate.stateMachine.AddStateMachineBehaviour<VRCAvatarParameterDriver>());
            if (reason == "ParameterCurve") state.motion = StaticCurve(EditorCurveBinding.FloatCurve("", typeof(Animator), "Output"), 1);
            if (reason == "Event") AnimationUtility.SetAnimationEvents((AnimationClip)state.motion, new[] { new AnimationEvent { functionName = "Observe" } });
            if (reason == "IK") candidate.iKPass = true;
            source.layers = source.layers.Concat(new[] { candidate }).ToArray();
            if (reason == "Synced")
            {
                var follower = EmptyLayer("Follower"); follower.syncedLayerIndex = 1;
                source.layers = source.layers.Concat(new[] { follower }).ToArray();
            }
            var context = new CloneContext(VRChatPlatformAnimatorBindings.Instance);
            var controller = context.Clone(source, VRCAvatarDescriptor.AnimLayerType.FX);
            if (reason == "Unknown")
            {
                var target = controller.Layers.ElementAt(1).StateMachine.DefaultState;
                target.Behaviours = target.Behaviours.Add(Track(ScriptableObject.CreateInstance<UnsupportedReachabilityBehaviour>()));
            }
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            if (reason == "CrossEnable")
            {
                var action = Controller(Clip()); Control(action.layers[0].stateMachine.defaultState, 1);
                entries.Add(VRCAvatarDescriptor.AnimLayerType.Action, context.Clone(action, VRCAvatarDescriptor.AnimLayerType.Action));
            }
            Assert.That(RemoveEmptyLayers(controller, entries).Layers, Is.EqualTo(removable ? 1 : 0));
        }

        [TestCase("Redundant", 2)]
        [TestCase("NoTracking", 0)]
        [TestCase("OtherHand", 0)]
        [TestCase("PartialCoverage", 0)]
        [TestCase("TrackingConflict", 0)]
        [TestCase("Reentry", 0)]
        [TestCase("WeightRaised", 0)]
        [TestCase("LiveControl", 0)]
        [TestCase("UncoveredMuscle", 0)]
        [TestCase("Parameter", 0)]
        [TestCase("Driver", 0)]
        [TestCase("Debug", 0)]
        [TestCase("Shared", 0)]
        [TestCase("Event", 0)]
        [TestCase("Cycle", 2)]
        [TestCase("CrossPlayable", 0)]
        [TestCase("MachineEnable", 0)]
        [TestCase("SyncedOverride", 0)]
        [TestCase("ConflictInOtherLayer", 0)]
        [TestCase("IndependentLivePair", 2)]
        public void ZeroWeightGroupRequiresRedundantStartupAndClosedControls(string scenario, int expected)
        {
            Mesh("Unused");
            const string muscle = "RightHand.Thumb.1 Stretched";
            var binding = EditorCurveBinding.FloatCurve("", typeof(Animator), muscle);
            var source = Controller(scenario == "UncoveredMuscle" ? Clip() : StaticCurve(binding, .2f));
            var baseline = source.layers[0].stateMachine.defaultState;
            var writer = EmptyLayer("Initializer", false);
            var pose = EmptyLayer("Pose", false, StaticCurve(binding, .6f));
            writer.defaultWeight = pose.defaultWeight = 0;
            pose.avatarMask = Track(new AvatarMask());
            var init = writer.stateMachine.defaultState;
            var output = pose.stateMachine.defaultState;
            Assert.That(((AnimationClip)output.motion).humanMotion, Is.True);
            VRCAnimatorLayerControl Control(AnimatorState state, int index, float weight)
            {
                var control = Track(state.AddStateMachineBehaviour<VRCAnimatorLayerControl>());
                control.playable = VRC_AnimatorLayerControl.BlendableLayer.Gesture;
                control.layer = index; control.goalWeight = weight; control.blendDuration = .25f;
                return control;
            }
            VRCAnimatorTrackingControl SetTracking(AnimatorState state)
            {
                var tracking = Track(state.AddStateMachineBehaviour<VRCAnimatorTrackingControl>());
                tracking.trackingRightFingers = VRC_AnimatorTrackingControl.TrackingType.Tracking;
                return tracking;
            }

            if (scenario != "NoTracking") SetTracking(baseline);
            Control(init, 2, scenario == "WeightRaised" ? 1 : 0);
            var write = SetTracking(init);
            if (scenario == "Debug") write.debugString = "Listening";
            if (scenario == "OtherHand") write.trackingLeftFingers = VRC_AnimatorTrackingControl.TrackingType.Tracking;
            if (scenario == "Reentry") Track(init.AddTransition(init)).hasExitTime = true;
            if (scenario == "Shared") baseline.behaviours = init.behaviours;
            if (scenario == "LiveControl") Control(baseline, 2, 0);
            if (scenario == "Cycle") Control(output, 1, 0);
            if (scenario == "Parameter") source.AddParameter(muscle, AnimatorControllerParameterType.Float);
            if (scenario == "Driver") Driver(output, "Output", 1);
            if (scenario == "Event") AnimationUtility.SetAnimationEvents((AnimationClip)output.motion,
                new[] { new AnimationEvent { functionName = "Observe" } });
            if (scenario == "TrackingConflict" || scenario == "PartialCoverage")
            {
                var other = Track(source.layers[0].stateMachine.AddState("Other")); other.motion = Clip();
                Track(baseline.AddTransition(other)).hasExitTime = true;
                if (scenario == "TrackingConflict")
                    SetTracking(other).trackingRightFingers = VRC_AnimatorTrackingControl.TrackingType.Animation;
            }
            source.layers = source.layers.Concat(new[] { writer, pose }).ToArray();
            if (scenario == "MachineEnable")
            {
                var enable = Track(source.layers[0].stateMachine.AddStateMachineBehaviour<VRCAnimatorLayerControl>());
                enable.playable = VRC_AnimatorLayerControl.BlendableLayer.Gesture;
                enable.layer = 1; enable.goalWeight = 1;
            }
            if (scenario == "SyncedOverride" || scenario == "ConflictInOtherLayer")
            {
                var extra = EmptyLayer("Other", false);
                if (scenario == "SyncedOverride") extra.syncedLayerIndex = 0;
                else SetTracking(extra.stateMachine.defaultState).trackingRightFingers =
                    VRC_AnimatorTrackingControl.TrackingType.Animation;
                source.layers = source.layers.Concat(new[] { extra }).ToArray();
            }
            if (scenario == "IndependentLivePair")
            {
                var active = EmptyLayer("Live", false);
                var target = EmptyLayer("Live target", false);
                active.defaultWeight = target.defaultWeight = 0;
                Control(active.stateMachine.defaultState, 4, 1);
                source.layers = source.layers.Concat(new[] { active, target }).ToArray();
            }
            var context = new CloneContext(VRChatPlatformAnimatorBindings.Instance);
            var controller = context.Clone(source, VRCAvatarDescriptor.AnimLayerType.Gesture);
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.Gesture] = controller };
            if (scenario == "SyncedOverride")
            {
                var follower = controller.Layers.Last();
                var enable = Track(ScriptableObject.CreateInstance<VRCAnimatorLayerControl>());
                enable.playable = VRC_AnimatorLayerControl.BlendableLayer.Gesture;
                enable.layer = controller.Layers.ElementAt(1).VirtualLayerIndex;
                enable.goalWeight = 1;
                follower.SyncedLayerBehaviourOverrides = follower.SyncedLayerBehaviourOverrides.Add(
                    controller.Layers.First().StateMachine.DefaultState,
                    System.Collections.Immutable.ImmutableList.Create<StateMachineBehaviour>(enable));
            }
            if (scenario == "CrossPlayable")
            {
                var action = Controller(Clip()); Control(action.layers[0].stateMachine.defaultState, 2, 1);
                entries.Add(VRCAvatarDescriptor.AnimLayerType.Action, context.Clone(action, VRCAvatarDescriptor.AnimLayerType.Action));
            }
            Assert.That(RemoveEmptyLayers(controller, entries).Layers, Is.EqualTo(expected));
            Assert.That(controller.Layers.Count(), Is.EqualTo(source.layers.Length - expected));
            if (scenario == "IndependentLivePair")
                Assert.That(controller.Layers.Select(l => l.Name), Is.EqualTo(new[] { "Base", "Live", "Live target" }));
            Assert.That(RemoveEmptyLayers(controller, entries).Layers, Is.Zero);
        }

        [Test]
        public void SdkPreparationKeepsZeroLayersAndDeclarationsForLateConsumers()
        {
            Mesh("a"); var source = Controller(Clip());
            source.AddParameter(new AnimatorControllerParameter { name = "LateInput", type = AnimatorControllerParameterType.Float, defaultFloat = .5f });
            var layer = EmptyLayer("Late target", false); layer.defaultWeight = 0;
            source.layers = source.layers.Concat(new[] { layer }).ToArray();
            var context = ExpressionBuild(null, source);
            context.GetState<AnimatorOptimizationState>().Settings = new AnimatorOptimizationSettings { StateLogic = true, ParameterDeclarations = true };
            AvatarOutputSdkFinalizer.Begin(root); AvatarOutputSdkFinalizer.Capture(context);
            AvatarOutputSdkFinalizer.PrepareTransport(root, o => Track(o));
            var descriptor = root.GetComponent<VRCAvatarDescriptor>();
            var prepared = (AnimatorController)descriptor.baseAnimationLayers.Single().animatorController;
            TrackControllerAssets(prepared);
            Assert.That(prepared.layers.Length, Is.EqualTo(2));
            Assert.That(prepared.parameters.Select(p => p.name), Does.Contain("LateInput"));
            var layers = prepared.layers;
            layers[1].defaultWeight = 1;
            var tree = Track(new BlendTree { blendType = BlendTreeType.Direct });
            tree.children = new[] { new ChildMotion { directBlendParameter = "LateInput", motion = StaticCurve(Binding("a"), 70), timeScale = 1 } };
            layers[1].stateMachine.defaultState.motion = tree;
            prepared.layers = layers;
            AvatarOutputSdkFinalizer.Complete(root, o => Track(o));
            var result = (AnimatorController)descriptor.baseAnimationLayers.Single().animatorController;
            TrackControllerAssets(result);
            Assert.That(result.layers.Length, Is.EqualTo(2));
            Assert.That(result.layers[1].defaultWeight, Is.EqualTo(1));
            Assert.That(result.parameters.Select(p => p.name), Does.Contain("LateInput"));
        }
    }
}
