using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDKBase;
using Parameter = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.Parameter;
using ValueType = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.ValueType;
using Operation = VRC.SDKBase.VRC_AvatarParameterDriver.Parameter;
using Change = VRC.SDKBase.VRC_AvatarParameterDriver.ChangeType;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase(Change.Set, false)] [TestCase(Change.Set, true)]
        [TestCase(Change.Add, false)] [TestCase(Change.Add, true)]
        [TestCase(Change.Random, false)] [TestCase(Change.Random, true)]
        public void DriverStorageOrderedCopyReadsTheClampedExpressionValue(Change operation, bool synced)
        {
            var operations = new List<Operation>();
            if (operation == Change.Add) operations.Add(SetOperation("Input", .75f));
            operations.Add(new Operation { name = "Input", type = operation, value = 2,
                valueMin = 2, valueMax = 3, chance = .5f });
            operations.Add(CopyOperation("Output", "Input"));
            var fixture = OrderedDriver(operations.ToArray());
            FreezeExpressions(new Parameter { name = "Input", valueType = ValueType.Float, networkSynced = synced });
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var driver = controller.Layers.First().StateMachine.DefaultState.Behaviours.OfType<VRC_AvatarParameterDriver>().Single();
            var facts = ParameterDriverDataflow.Evaluate(driver, new[] { controller }, _ => ParameterValues.Unknown,
                storage: ParameterDriverStorage.Capture(root));
            Assert.That(facts.Last().TryGetConstant(out float value), Is.True);
            Assert.That(value, Is.EqualTo(1));
            var analysis = AnimatorReachability.Analyze(root, new[] { controller });
            Assert.That(analysis.Values("Output").CanSatisfy(new[] {
                new AnimatorCondition { mode = AnimatorConditionMode.Greater, threshold = .5f },
                new AnimatorCondition { mode = AnimatorConditionMode.Less, threshold = 1.5f }
            }), Is.True, "The reachable value must not be replaced by the unclamped authored value 2.");
        }

        [TestCase(false)] [TestCase(true)]
        public void DriverStorageReachabilityRetainsTheClampedBranch(bool expression)
        {
            var fixture = OrderedDriver(SetOperation("Input", 2), CopyOperation("Output", "Input"));
            if (expression) FreezeExpressions(new Parameter { name = "Input", valueType = ValueType.Float });
            var machine = fixture.source.layers[0].stateMachine;
            var branch = machine.AddState("Requires clamped value"); branch.motion = Clip();
            var transition = machine.defaultState.AddTransition(branch);
            transition.hasExitTime = false; transition.duration = 0;
            transition.AddCondition(AnimatorConditionMode.Greater, .5f, "Output");
            transition.AddCondition(AnimatorConditionMode.Less, 1.5f, "Output");
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var analysis = AnimatorReachability.Analyze(root, new[] { controller });
            var target = controller.AllReachableNodes().OfType<VirtualState>().Single(s => s.Name == branch.name);
            Assert.That(analysis.IsReachable(target), Is.EqualTo(expression));
        }

        [TestCase(false, 2f, 1f)] [TestCase(false, -2f, -1f)]
        [TestCase(true, -0.5f, 0f)] [TestCase(true, 0.25f, 0.25f)]
        public void DriverStorageFloatCopyIsNotClampedLikeSet(bool unsigned, float input, float assigned)
        {
            var storage = new ParameterDriverStorage(new[] { new Parameter { name = "Output", valueType = ValueType.Float,
                flippedRepresentation = unsigned, bitWidth = 7 } });
            var type = AnimatorControllerParameterType.Float;
            Assert.That(storage.Store("Output", type, Change.Copy, ParameterValues.Constant(input)).TryGetConstant(out float copied), Is.True);
            Assert.That(storage.Store("Output", type, Change.Set, ParameterValues.Constant(input)).TryGetConstant(out float set), Is.True);
            Assert.That(copied, Is.EqualTo(input)); Assert.That(set, Is.EqualTo(assigned));
            Assert.That(storage.CanReplaceCopyWithSet("Output", type, input), Is.EqualTo(input == assigned));
        }

        [TestCase(false, 2f)] [TestCase(false, -2f)] [TestCase(false, .25f)]
        [TestCase(true, -.25f)] [TestCase(true, .25f)]
        public void DriverStorageConstantRewritePreservesExpressionOutputs(bool unsigned, float input)
        {
            var fixture = ConstantDriverChain();
            ((VRC_AvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = input;
            FreezeExpressions(new Parameter { name = "Output", valueType = ValueType.Float, flippedRepresentation = unsigned });
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            var operation = ConstantRead(controller).parameters.Single();
            float minimum = unsigned ? 0 : -1;
            bool inRange = input >= minimum && input <= 1;
            Assert.That(operation.type, Is.EqualTo(inRange ? Change.Set : Change.Copy));
            // Replay the documented callback rules independently of the optimizer.
            float actual = operation.type == Change.Copy ? input : Mathf.Clamp(operation.value, minimum, 1);
            Assert.That(actual, Is.EqualTo(input));
            Assert.That(fixture.read.parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase(false, 3, -2, 0)] [TestCase(false, 3, 12, 7)]
        [TestCase(true, 3, -9, -4)] [TestCase(true, 3, 12, 3)]
        [TestCase(false, 0, 300, 3)] [TestCase(false, 1, 300, 3)]
        [TestCase(false, 255, 300, 255)] [TestCase(true, 255, -300, -128)]
        public void DriverStorageUsesIntegerRepresentationAndBitWidth(bool signed, int bits, float input, float expected)
        {
            var storage = new ParameterDriverStorage(new[] { new Parameter { name = "Integer", valueType = ValueType.Int,
                bitWidth = (byte)bits, flippedRepresentation = signed } });
            var type = AnimatorControllerParameterType.Int;
            Assert.That(storage.Store("Integer", type, Change.Set, ParameterValues.Constant(input)).TryGetConstant(out float stored), Is.True);
            Assert.That(stored, Is.EqualTo(expected));
            Assert.That(storage.CanReplaceCopyWithSet("Integer", type, input), Is.EqualTo(input == expected));
        }

        [Test]
        public void DriverStorageClampingKeepsFiniteHolesAndSignedZero()
        {
            var domain = ParameterValues.Constant(-4).Union(ParameterValues.Constant(.5)).Union(ParameterValues.Constant(4)).Clamp(-1, 1);
            Assert.That(domain.CanSatisfy(new[] { new AnimatorCondition { mode = AnimatorConditionMode.Equals, threshold = 0 } }), Is.False);
            foreach (float value in new[] { -1f, .5f, 1f })
                Assert.That(domain.CanSatisfy(new[] { new AnimatorCondition { mode = AnimatorConditionMode.Equals, threshold = value } }), Is.True);
            float negativeZero = BitConverter.Int32BitsToSingle(int.MinValue);
            Assert.That(ParameterValues.Constant(negativeZero).Clamp(0, 1).TryGetConstant(out float zero), Is.True);
            Assert.That(BitConverter.SingleToInt32Bits(zero), Is.EqualTo(int.MinValue));
        }

        [Test]
        public void DriverStorageUnknownAndConflictingDeclarationsDoNotProduceConstantProofs()
        {
            var storage = new ParameterDriverStorage(new[] {
                new Parameter { name = "Conflict", valueType = ValueType.Float },
                new Parameter { name = "Conflict", valueType = ValueType.Float, flippedRepresentation = true },
                new Parameter { name = "Float", valueType = ValueType.Float }
            });
            Assert.That(storage.CanReplaceCopyWithSet("Conflict", AnimatorControllerParameterType.Float, .25f), Is.False);
            Assert.That(storage.CanReplaceCopyWithSet("Float", AnimatorControllerParameterType.Int, -2), Is.False);
            Assert.That(storage.CanReplaceCopyWithSet("Float", AnimatorControllerParameterType.Int, 1), Is.True);
            Assert.That(storage.Store("Float", AnimatorControllerParameterType.Float, Change.Set, ParameterValues.Unknown).TryGetConstant(out _), Is.False);
            Assert.That(storage.CanReplaceCopyWithSet("Private", AnimatorControllerParameterType.Float, 10), Is.True);
        }

        [TestCase(AnimatorControllerParameterType.Float, -.5f, false, true)]
        [TestCase(AnimatorControllerParameterType.Float, -.5f, true, true)]
        [TestCase(AnimatorControllerParameterType.Int, -.5f, false, false)]
        [TestCase(AnimatorControllerParameterType.Int, -.5f, true, false)]
        [TestCase(AnimatorControllerParameterType.Bool, .25f, false, false)]
        [TestCase(AnimatorControllerParameterType.Bool, .25f, true, false)]
        [TestCase(AnimatorControllerParameterType.Int, 1f, false, true)]
        [TestCase(AnimatorControllerParameterType.Int, 1f, true, true)]
        [TestCase(AnimatorControllerParameterType.Bool, 1f, false, true)]
        [TestCase(AnimatorControllerParameterType.Bool, 1f, true, true)]
        public void DriverStorageRewriteChecksEveryDestinationDeclaration(
            AnimatorControllerParameterType otherType, float value, bool reverse, bool rewrite)
        {
            var fixture = ConstantDriverChain();
            ((VRC_AvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = value;
            var other = Controller(Clip());
            other.AddParameter("Output", otherType);
            var clone = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var controller = clone.Clone(fixture.source);
            var second = clone.Clone(other);
            DriverConstantPropagation.Apply(root, reverse ? new[] { second, controller } : new[] { controller, second });
            var operation = ConstantRead(controller).parameters.Single();
            Assert.That(operation.type, Is.EqualTo(rewrite ? Change.Set : Change.Copy),
                "The proof must include every playable's destination storage, regardless of enumeration order.");
            if (rewrite) Assert.That(operation.value, Is.EqualTo(value));
        }

        [TestCase(false, false)] [TestCase(false, true)]
        [TestCase(true, false)] [TestCase(true, true)]
        public void DriverStorageLocalRemoteAndTransportMetadataDoNotChangeCopySemantics(bool local, bool synced)
        {
            var fixture = ConstantDriverChain(local);
            ((VRC_AvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = 2;
            FreezeExpressions(new Parameter { name = "Output", valueType = ValueType.Float,
                flippedRepresentation = true, bitWidth = 3, networkSynced = synced });
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [Test]
        public void DriverStorageFallbackReevaluatesZeroAddsAfterEarlierCopyWrites()
        {
            var fixture = OrderedDriver(SetOperation("Scratch", 2), CopyOperation("Input", "Scratch"),
                new Operation { type = Change.Add, name = "Input", value = 0 }, CopyOperation("Output", "Input"),
                new Operation { type = (Change)999, name = "Other" });
            FreezeExpressions(new Parameter { name = "Input", valueType = ValueType.Float });
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var analysis = AnimatorReachability.AnalyzeWithInputBounds(root, new[] { controller },
                new Dictionary<string, ParameterValues> { ["Input"] = ParameterValues.Constant(0) }, null);
            Assert.That(analysis.FallbackReason, Is.Null);
            Assert.That(analysis.Values("Output").CanSatisfy(new[] {
                new AnimatorCondition { mode = AnimatorConditionMode.Equals, threshold = 1 }
            }), Is.True, "Copy writes 2 before Add 0 clamps it to 1, including in the unordered fallback.");
        }

        [Test]
        public void DriverStorageGeneratedProgramsCoverEveryIntermediateClampedWrite()
        {
            var fixture = OrderedDriver();
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var driver = controller.Layers.First().StateMachine.DefaultState.Behaviours.OfType<VRC_AvatarParameterDriver>().Single();
            var storage = new ParameterDriverStorage(new[] {
                new Parameter { name = "Input", valueType = ValueType.Float },
                new Parameter { name = "Scratch", valueType = ValueType.Float, flippedRepresentation = true }
            });
            string[] names = { "Input", "Scratch", "Output", "Other" };
            var random = new System.Random(376191);
            for (int program = 0; program < 300; program++)
            {
                driver.parameters = Enumerable.Range(0, 12).Select(_ => new Operation {
                    name = names[random.Next(names.Length)], source = names[random.Next(names.Length)],
                    type = new[] { Change.Set, Change.Add, Change.Copy }[random.Next(3)], value = random.Next(-12, 13) / 4f
                }).ToList();
                var facts = ParameterDriverDataflow.Evaluate(driver, new[] { controller }, _ => ParameterValues.Unknown, storage: storage);
                Assert.That(facts, Is.Not.Null);
                for (int execution = 0; execution < 6; execution++)
                {
                    var values = names.ToDictionary(n => n, _ => random.Next(-16, 17) / 4f);
                    for (int i = 0; i < driver.parameters.Count; i++)
                    {
                        var op = driver.parameters[i];
                        float value = op.type == Change.Set ? op.value : op.type == Change.Copy ? values[op.source] : values[op.name] + op.value;
                        if (op.type != Change.Copy && (op.name == "Input" || op.name == "Scratch"))
                            value = Mathf.Clamp(value, op.name == "Input" ? -1 : 0, 1);
                        values[op.name] = value;
                        Assert.That(facts[i].CanSatisfy(new[] { new AnimatorCondition { mode = AnimatorConditionMode.Equals, threshold = value } }),
                            Is.True, "Program " + program + ", write " + i);
                    }
                }
            }
        }
    }
}
