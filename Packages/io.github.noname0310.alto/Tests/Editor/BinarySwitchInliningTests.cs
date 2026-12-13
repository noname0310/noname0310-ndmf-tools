using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.AnimatorOptimization;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase("direct", 1)]
        [TestCase("disabled", 0)]
        [TestCase("early", 0)]
        [TestCase("blend", 0)]
        [TestCase("other writer", 0)]
        [TestCase("protected", 0)]
        [TestCase("delay", 0)]
        [TestCase("fractional", 0)]
        [TestCase("hold", 0)]
        [TestCase("masked", 0)]
        [TestCase("incomplete", 0)]
        public void InlineBinaryRelayRespectsTimingAndOwnership(string mode, int expected)
        {
            const string gate = "Visibility";
            var original = Controller(StaticCurve(ParameterBinding(gate), 0),
                                      StaticCurve(ParameterBinding(gate), mode == "fractional" ? .6f : 1));
            original.AddParameter(gate, AnimatorControllerParameterType.Float);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(original);
            var baseLayer = controller.Layers.First();
            var sources = baseLayer.StateMachine.States.Select(s => (VirtualClip)s.State.Motion).ToArray();
            var layer = controller.AddLayer(LayerPriority.Default, "Relay");
            layer.DefaultWeight = 1;
            if (mode == "masked") layer.DefaultWeight = .5f;
            var sm = layer.StateMachine;
            var binding = EditorCurveBinding.FloatCurve("Body", typeof(SkinnedMeshRenderer), "blendShape.Fit");
            VirtualState State(string label, float value)
            {
                var clip = VirtualClip.Create(label);
                clip.SetFloatCurve(binding, AnimationCurve.Constant(0, 1, value));
                var state = sm.AddState(label, clip);
                state.WriteDefaultValues = mode != "hold";
                return state;
            }
            var on = State("Active", 80);
            var off = sm.DefaultState = State("Rest", 15);
            if (mode == "incomplete")
                ((VirtualClip)off.Motion).SetFloatCurve(binding, null);
            if (mode == "other writer")
                sources[0].SetFloatCurve(binding, AnimationCurve.Constant(0, 1, 50));
            void Connect(VirtualState from, VirtualState to, AnimatorConditionMode comparison)
            {
                var t = VirtualStateTransition.Create();
                t.SetDestination(to);
                t.Duration = mode == "blend" ? .1f : 0;
                t.ExitTime = mode == "delay" ? .25f : (float?)null;
                t.Conditions = ImmutableList.Create(new AnimatorCondition {
                    mode = comparison, parameter = gate, threshold = .5f
                });
                from.Transitions = ImmutableList.Create(t);
            }
            Connect(off, on, AnimatorConditionMode.Greater);
            Connect(on, off, AnimatorConditionMode.Less);
            var report = AnimatorOptimizer.Optimize(root, new[] { controller },
                new AnimatorOptimizationSettings { InlineSwitches = mode != "disabled" },
                preservedParameters: mode == "protected" ? new[] { gate } : null,
                controllerEntries: new Dictionary<object, VirtualAnimatorController> {
                    [VRCAvatarDescriptor.AnimLayerType.FX] = controller
                }, finalParameterDeclarations: mode != "early");
            Assert.AreEqual(expected, report.InlinedSwitches, report.Fallback);
            Assert.AreEqual(2 - expected, controller.Layers.Count());
            if (expected != 0)
            {
                Assert.AreEqual(15, sources[0].GetFloatCurve(binding).Evaluate(0));
                Assert.AreEqual(80, sources[1].GetFloatCurve(binding).Evaluate(0));
            }
            else
                Assert.IsFalse(sources[1].GetFloatCurveBindings().Contains(binding));
        }
    }
}
