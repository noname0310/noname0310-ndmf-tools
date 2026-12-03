using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [Test]
        public void AdversarialAnimatorCompositionMatchesNestedNativeEntryExitAndInterruption(
            [Values(false, true)] bool writeDefaults, [Values(false, true)] bool blending,
            [Values(false, true)] bool entryOverride, [Values(5, 20, 90)] int fps)
        {
            Mesh("Nested output", "Overlay output");
            var descriptor = root.AddComponent<VRCAvatarDescriptor>();
            descriptor.baseAnimationLayers = Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            descriptor.specialAnimationLayers = Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            var expressions = Track(ScriptableObject.CreateInstance<VRCExpressionParameters>());
            expressions.parameters = new[] { "Gate", "Choice", "Phase", "Back" }.Select(name =>
                new VRCExpressionParameters.Parameter { name = name, valueType = name == "Phase" ?
                    VRCExpressionParameters.ValueType.Float : name == "Choice" ? VRCExpressionParameters.ValueType.Int :
                    VRCExpressionParameters.ValueType.Bool, networkSynced = true }).ToArray();
            descriptor.expressionParameters = expressions; descriptor.customExpressions = true;
            AnimationClip Output(float value) => StaticCurve(Binding("Nested output"), value);
            var source = Controller(Output(5));
            source.parameters = new[] {
                new AnimatorControllerParameter { name = "Gate", type = AnimatorControllerParameterType.Bool },
                new AnimatorControllerParameter { name = "Back", type = AnimatorControllerParameterType.Bool },
                new AnimatorControllerParameter { name = "Choice", type = AnimatorControllerParameterType.Int },
                new AnimatorControllerParameter { name = "Phase", type = AnimatorControllerParameterType.Float }
            };
            var machine = source.layers[0].stateMachine; machine.name = source.layers[0].name;
            var idle = machine.defaultState; idle.name = "Idle";
            var a = Track(machine.AddStateMachine("Branch A"));
            var b = Track(machine.AddStateMachine("Branch B"));
            AnimatorState State(AnimatorStateMachine owner, string name, float output)
            { var state = Track(owner.AddState(name)); state.motion = Output(output); state.writeDefaultValues = writeDefaults; return state; }
            var a0 = State(a, "A0", 20); var a1 = State(a, "A1", 40); a.defaultState = a0;
            var b0 = State(b, "B0", 60); var b1 = State(b, "B1", 80); b.defaultState = b0;
            var panic = State(machine, "Interrupt", 95);
            var dead = State(a, "Muted sentinel", 100);
            idle.writeDefaultValues = writeDefaults;
            void Configure(AnimatorStateTransition transition, string name, AnimatorConditionMode mode, float value = 0)
            {
                Track(transition); transition.hasExitTime = false; transition.hasFixedDuration = true;
                transition.duration = blending ? .13f : 0; transition.canTransitionToSelf = false;
                transition.interruptionSource = blending ? TransitionInterruptionSource.SourceThenDestination : TransitionInterruptionSource.None;
                transition.AddCondition(mode, value, name);
            }
            Configure(idle.AddTransition(a), "Gate", AnimatorConditionMode.If);
            Configure(a0.AddTransition(a1), "Choice", AnimatorConditionMode.Equals, 1);
            Configure(a1.AddExitTransition(), "Phase", AnimatorConditionMode.Greater, .5f);
            Track(machine.AddStateMachineTransition(a, b));
            Configure(b0.AddTransition(b1), "Choice", AnimatorConditionMode.Equals, 1);
            Configure(b1.AddExitTransition(), "Back", AnimatorConditionMode.If);
            Track(machine.AddStateMachineTransition(b, idle));
            Configure(machine.AddAnyStateTransition(panic), "Phase", AnimatorConditionMode.Less, -.5f);
            Configure(panic.AddTransition(idle), "Phase", AnimatorConditionMode.Greater, .5f);
            var muted = a0.AddTransition(dead); Configure(muted, "Gate", AnimatorConditionMode.If); muted.mute = true;
            if (entryOverride)
            {
                var entry = Track(a.AddEntryTransition(a1)); entry.AddCondition(AnimatorConditionMode.Equals, 1, "Choice");
            }
            // An independently weighted layer writes only the other output.
            var overlay = Track(new AnimatorStateMachine { name = "Overlay" });
            var overlayState = Track(overlay.AddState("Overlay")); overlayState.writeDefaultValues = writeDefaults;
            overlayState.motion = StaticCurve(Binding("Overlay output"), 73); overlay.defaultState = overlayState;
            source.AddLayer(new AnimatorControllerLayer { name = "Overlay", stateMachine = overlay, defaultWeight = .6f });

            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(source);
            var analysis = AnimatorReachability.Analyze(root, new[] { controller });
            Assert.That(analysis.FallbackReason, Is.Null);
            var states = new Dictionary<int, VirtualState>();
            void Index(VirtualStateMachine node, string path)
            {
                foreach (var child in node.States) states.Add(Animator.StringToHash(path + "." + child.State.Name), child.State);
                foreach (var child in node.StateMachines) Index(child.StateMachine, path + "." + child.StateMachine.Name);
            }
            foreach (var layer in controller.Layers) Index(layer.StateMachine, layer.StateMachine.Name);
            var before = SampleNestedComposition(source, fps, states, analysis);
            Assert.That(before.Select(v => v.Current).Distinct().Count(), Is.GreaterThanOrEqualTo(4), "The input trace must traverse nested machines.");
            var report = AnimatorOptimizer.Optimize(root, new[] { controller }, new AnimatorOptimizationSettings { Unreachable = true }, analysis: analysis);
            Assert.That(report.States, Is.GreaterThanOrEqualTo(1), "The muted sentinel must be pruned.");
            var after = SampleNestedComposition(CommitAnimator(controller, PolicyChild("Serialization target")), fps, states, analysis);
            for (int frame = 0; frame < before.Count; frame++)
            {
                Assert.That(after[frame].Current, Is.EqualTo(before[frame].Current), "Current state at frame " + frame);
                Assert.That(after[frame].Next, Is.EqualTo(before[frame].Next), "Transition target at frame " + frame);
                Assert.That(after[frame].Output.x, Is.EqualTo(before[frame].Output.x).Within(.001f), "Base output at frame " + frame);
                Assert.That(after[frame].Output.y, Is.EqualTo(before[frame].Output.y).Within(.001f), "Overlay output at frame " + frame);
            }
            Assert.That(a.states.Any(s => s.state == dead), Is.True, "Authored assets remain unchanged.");
        }

        private List<(int Current, int Next, Vector2 Output)> SampleNestedComposition(AnimatorController controller, int fps,
            Dictionary<int, VirtualState> states, AnimatorReachability analysis)
        {
            renderer.SetBlendShapeWeight(0, 11); renderer.SetBlendShapeWeight(1, 17);
            var animator = root.AddComponent<Animator>(); animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            var graph = PlayableGraph.Create("ALTO nested-machine differential test");
            try
            {
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var playable = AnimatorControllerPlayable.Create(graph, controller);
                AnimationPlayableOutput.Create(graph, "Avatar", animator).SetSourcePlayable(playable); graph.Play();
                var result = new List<(int Current, int Next, Vector2 Output)>();
                for (int frame = 0; frame < 120; frame++)
                {
                    int phase = frame % 40;
                    playable.SetBool("Gate", phase >= 2 && phase < 28);
                    playable.SetInteger("Choice", phase >= 6 ? 1 : 0);
                    playable.SetFloat("Phase", phase >= 28 && phase < 34 ? -1 : phase >= 12 ? 1 : 0);
                    playable.SetBool("Back", phase >= 22);
                    playable.SetLayerWeight(1, phase % 3 == 0 ? 0 : phase % 3 == 1 ? .3f : 1);
                    graph.Evaluate(1f / fps);
                    int current = playable.GetCurrentAnimatorStateInfo(0).fullPathHash;
                    int next = playable.IsInTransition(0) ? playable.GetNextAnimatorStateInfo(0).fullPathHash : 0;
                    foreach (int hash in next == 0 ? new[] { current } : new[] { current, next })
                    {
                        Assert.That(states.ContainsKey(hash), Is.True, "Unexpected native state hash " + hash);
                        Assert.That(analysis.IsReachable(states[hash]), Is.True, "Native state was incorrectly pruned: " + states[hash].Name);
                    }
                    result.Add((current, next, new Vector2(renderer.GetBlendShapeWeight(0), renderer.GetBlendShapeWeight(1))));
                }
                return result;
            }
            finally { graph.Destroy(); Object.DestroyImmediate(animator); }
        }
    }
}
