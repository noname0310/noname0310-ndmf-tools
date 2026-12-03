using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.ParameterLayout;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Change = VRC.SDKBase.VRC_AvatarParameterDriver.ChangeType;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private (AnimatorController source, AnimatorState snapshot, AnimatorState publish, VRCAvatarParameterDriver read)
            ConstantDriverChain(bool local = false)
        {
            if (root.GetComponent<VRCAvatarDescriptor>() == null) root.AddComponent<VRCAvatarDescriptor>();
            var fixture = OrderedDriver(SetOperation("Scratch", 1));
            fixture.source.AddParameter("IsLocal", AnimatorControllerParameterType.Bool);
            fixture.source.AddParameter("Gate", AnimatorControllerParameterType.Bool);
            var parameters = fixture.source.parameters; parameters.Single(p => p.name == "Gate").defaultBool = true;
            fixture.source.parameters = parameters;
            var machine = fixture.source.layers[0].stateMachine;
            var snapshot = machine.defaultState; snapshot.name = "Snapshot"; fixture.driver.localOnly = local;
            var publish = machine.AddState("Publish"); publish.motion = Clip();
            var read = Track(publish.AddStateMachineBehaviour<VRCAvatarParameterDriver>());
            read.localOnly = local; read.parameters = new() { CopyOperation("Output", "Scratch") };
            ConstantEdge(snapshot, publish, "Gate", true);
            ConstantEdge(publish, snapshot, "Gate", true);
            if (local)
            {
                var initialize = machine.AddState("Initialize"); initialize.motion = Clip(); machine.defaultState = initialize;
                var remote = machine.AddState("Remote"); remote.motion = Clip();
                ConstantEdge(initialize, snapshot, "IsLocal", true); ConstantEdge(initialize, remote, "IsLocal", false);
            }
            return (fixture.source, snapshot, publish, read);
        }

        private static AnimatorStateTransition ConstantEdge(AnimatorState from, AnimatorState to, string parameter, bool value)
        {
            var transition = from.AddTransition(to); transition.duration = 0; transition.hasExitTime = false;
            transition.interruptionSource = TransitionInterruptionSource.None;
            transition.AddCondition(value ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0, parameter);
            return transition;
        }

        private static VRC_AvatarParameterDriver ConstantRead(VirtualAnimatorController controller) => controller.AllReachableNodes()
            .OfType<VirtualState>().Single(s => s.Name == "Publish").Behaviours.OfType<VRC_AvatarParameterDriver>().Single();

        [TestCase(false)] [TestCase(true)]
        public void DriverConstantsFoldDominatedReadsAcrossLoopsAndInstances(bool local)
        {
            var fixture = ConstantDriverChain(local);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            Assert.That(DriverConstantPropagation.Apply(root, new[] { controller }), Is.EqualTo(1));
            var operation = ConstantRead(controller).parameters.Single();
            Assert.That(operation.type, Is.EqualTo(Change.Set)); Assert.That(operation.value, Is.EqualTo(1));
            Assert.That(operation.source, Is.Null.Or.Empty);
            Assert.That(fixture.read.parameters.Single().type, Is.EqualTo(Change.Copy), "Source assets remain unchanged");
            Assert.That(DriverConstantPropagation.Apply(root, new[] { controller }), Is.Zero, "Rewrite is idempotent");
        }

        [TestCase("Bypass")] [TestCase("InitialRead")] [TestCase("OtherLayer")] [TestCase("OtherController")]
        [TestCase("Animated")] [TestCase("Preserved")] [TestCase("RemoteRead")]
        [TestCase("Interruptible")] [TestCase("Blend")] [TestCase("AnyState")]
        [TestCase("TwoCallbacks")] [TestCase("SharedBehaviour")] [TestCase("Nested")]
        [TestCase("LocalIdentityWrite")] [TestCase("ConflictingDefault")]
        public void DriverConstantsRetainReadsWithoutAMustValue(string reason)
        {
            var fixture = ConstantDriverChain(reason == "RemoteRead" || reason == "LocalIdentityWrite");
            var machine = fixture.source.layers[0].stateMachine;
            var sources = new List<AnimatorController> { fixture.source };
            if (reason == "Bypass")
            {
                var entry = machine.AddState("Bypass"); entry.motion = Clip(); machine.defaultState = entry;
                ConstantEdge(entry, fixture.publish, "Gate", true);
                ConstantEdge(entry, fixture.snapshot, "Gate", false);
            }
            if (reason == "InitialRead") machine.defaultState = fixture.publish;
            if (reason == "SharedBehaviour")
            {
                var before = machine.AddState("Before"); before.motion = Clip(); machine.defaultState = before;
                ConstantEdge(before, fixture.snapshot, "Gate", true);
            }
            if (reason == "RemoteRead")
            {
                fixture.read.localOnly = false;
                ConstantEdge(machine.states.Single(s => s.state.name == "Remote").state, fixture.publish, "Gate", true);
            }
            if (reason == "LocalIdentityWrite")
                ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Insert(0, SetOperation("IsLocal", 1));
            if (reason == "Interruptible") fixture.snapshot.transitions[0].interruptionSource = TransitionInterruptionSource.Source;
            if (reason == "Blend") fixture.snapshot.transitions[0].duration = .1f;
            if (reason == "AnyState") machine.AddAnyStateTransition(fixture.publish).AddCondition(AnimatorConditionMode.If, 0, "Gate");
            if (reason == "Nested") machine.AddStateMachine("Nested").AddState("Unused");
            if (reason == "TwoCallbacks")
                Track(fixture.snapshot.AddStateMachineBehaviour<VRCAvatarParameterDriver>()).parameters = new() { SetOperation("Scratch", 0) };
            if (reason == "Animated")
            {
                var clip = Clip(); AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), "Scratch"), AnimationCurve.Constant(0, 1, 0));
                fixture.snapshot.motion = clip;
            }
            if (reason == "OtherLayer")
            {
                fixture.source.AddLayer("Other"); var other = fixture.source.layers.Last().stateMachine.AddState("Other"); other.motion = Clip();
                Track(other.AddStateMachineBehaviour<VRCAvatarParameterDriver>()).parameters = new() { SetOperation("Scratch", 0) };
            }
            if (reason == "OtherController" || reason == "ConflictingDefault")
            {
                var other = OrderedDriver(SetOperation("Scratch", 0)).source; sources.Add(other);
                if (reason == "ConflictingDefault")
                {
                    var parameters = other.parameters; parameters.Single(p => p.name == "Scratch").defaultFloat = 2; other.parameters = parameters;
                }
            }
            var clone = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var controllers = sources.Select(s => clone.Clone(s)).ToArray();
            if (reason == "SharedBehaviour")
            {
                var state = controllers[0].Layers.First().StateMachine.DefaultState;
                state.Behaviours = ImmutableList.Create<StateMachineBehaviour>(ConstantRead(controllers[0]));
            }
            DriverConstantPropagation.Apply(root, controllers, reason == "Preserved" ? new[] { "Scratch" } : null);
            Assert.That(ConstantRead(controllers[0]).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase(false)] [TestCase(true)]
        public void DriverConstantsUseLifetimeInvariantsInComplexMachines(bool negativeZero)
        {
            float value = negativeZero ? BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)) : .25f;
            var fixture = ConstantDriverChain();
            var parameters = fixture.source.parameters; parameters.Single(p => p.name == "Scratch").defaultFloat = value; fixture.source.parameters = parameters;
            ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = value;
            fixture.source.layers[0].stateMachine.AddStateMachine("Nested").AddState("Unused");
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Set));
            Assert.That(BitConverter.SingleToInt32Bits(ConstantRead(controller).parameters.Single().value), Is.EqualTo(BitConverter.SingleToInt32Bits(value)));
        }

        [Test]
        public void DriverConstantsDoNotCollapseDifferentSignedZeroDefaults()
        {
            var fixture = ConstantDriverChain();
            ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = BitConverter.Int32BitsToSingle(unchecked((int)0x80000000));
            fixture.source.layers[0].stateMachine.defaultState = fixture.publish;
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase("Expression")] [TestCase("Contact")] [TestCase("NativeTracking")]
        public void DriverConstantsNeverTreatRuntimeInputsAsPrivateStorage(string reason)
        {
            var fixture = ConstantDriverChain();
            if (reason == "Expression") FreezeExpressions(new VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.Parameter {
                name = "Scratch", valueType = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.ValueType.Float, networkSynced = false
            });
            if (reason == "Contact") root.AddComponent<VRC.SDK3.Dynamics.Contact.Components.VRCContactReceiver>().parameter = "Scratch";
            if (reason == "NativeTracking")
            {
                var descriptor = root.GetComponent<VRCAvatarDescriptor>(); descriptor.enableFaceTracking = true;
                descriptor.faceTrackingParameterBehaviors = new() { new() {
                    targetMode = VRCAvatarDescriptor.ParameterBehaviorTargetMode.ForwardToAnimator, outputParameterName = "Scratch"
                } };
            }
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase(AnimatorControllerParameterType.Bool)] [TestCase(AnimatorControllerParameterType.Int)]
        public void DriverConstantsRespectNativeZeroStorage(AnimatorControllerParameterType type)
        {
            var fixture = ConstantDriverChain();
            var parameters = fixture.source.parameters; parameters.Single(p => p.name == "Scratch").type = type; fixture.source.parameters = parameters;
            ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single().value = BitConverter.Int32BitsToSingle(int.MinValue);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Set));
            Assert.That(BitConverter.SingleToInt32Bits(ConstantRead(controller).parameters.Single().value), Is.Zero);
        }

        [TestCase(false)] [TestCase(true)]
        public void DriverConstantsKeepChildAnimatorAndOpaqueInterfaces(bool marker)
        {
            var fixture = ConstantDriverChain(true);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            Dictionary<object, VirtualAnimatorController> entries = null;
            if (marker) controller.Layers.First().StateMachine.DefaultState.Motion = VirtualClip.FromMarker(Clip());
            else
            {
                var child = PolicyChild("Child").AddComponent<Animator>(); child.runtimeAnimatorController = fixture.source;
                entries = new() { [child] = controller };
            }
            DriverConstantPropagation.Apply(root, new[] { controller }, entries: entries);
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [Test]
        public void DriverConstantsDoNotTreatASharedLayerAsASingleExecutionOwner()
        {
            var fixture = ConstantDriverChain();
            var first = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var second = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            second.Layers = first.Layers.ToArray();
            DriverConstantPropagation.Apply(root, new[] { first, second });
            Assert.That(ConstantRead(first).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase("Range")] [TestCase("Random")] [TestCase("IntOverflow")] [TestCase("Missing")]
        public void DriverConstantsDoNotGuessUnsupportedValues(string reason)
        {
            var fixture = ConstantDriverChain();
            var operation = ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Single();
            if (reason == "Range")
            {
                fixture.read.parameters[0].convertRange = true;
                fixture.read.parameters[0].sourceMax = 1; fixture.read.parameters[0].destMax = 2;
            }
            if (reason == "Random") { operation.type = Change.Random; operation.valueMin = 0; operation.valueMax = 1; }
            if (reason == "IntOverflow")
            {
                var parameters = fixture.source.parameters; parameters.Single(p => p.name == "Scratch").type = AnimatorControllerParameterType.Int;
                parameters.Single(p => p.name == "Scratch").defaultInt = 16777217; fixture.source.parameters = parameters;
            }
            if (reason == "Missing") fixture.source.parameters = fixture.source.parameters.Where(p => p.name != "Scratch").ToArray();
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase(false)] [TestCase(true)]
        public void DriverConstantsRespectOrderedOperationsWithinOneCallback(bool readFirst)
        {
            var fixture = OrderedDriver();
            fixture.driver.parameters = readFirst ? new() { CopyOperation("Output", "Scratch"), SetOperation("Scratch", 1) }
                : new() { SetOperation("Scratch", 1), CopyOperation("Output", "Scratch") };
            // No transition proof is available, so the first read sees a lifetime union.
            fixture.source.layers[0].stateMachine.AddStateMachine("Nested").AddState("Unused");
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            var read = controller.Layers.First().StateMachine.DefaultState.Behaviours.OfType<VRC_AvatarParameterDriver>().Single().parameters.Single(p => p.name == "Output");
            Assert.That(read.type, Is.EqualTo(readFirst ? Change.Copy : Change.Set));
        }

        [TestCase(false, false)] [TestCase(false, true)]
        [TestCase(true, false)] [TestCase(true, true)]
        public void DriverConstantsRetainStorageAccessibleToUnreachableBehaviourInitialization(bool crossController, bool machineBehaviour)
        {
            var fixture = ConstantDriverChain();
            ((VRCAvatarParameterDriver)fixture.snapshot.behaviours.Single()).parameters.Clear();
            var host = crossController ? Controller(Clip()) : fixture.source;
            var nested = Track(host.layers[0].stateMachine.AddStateMachine("Opaque initialization"));
            nested.defaultState = Track(nested.AddState("Unreachable state")); nested.defaultState.motion = Clip();
            var clone = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var controller = clone.Clone(fixture.source); var other = crossController ? clone.Clone(host) : controller;
            var machine = other.AllReachableNodes().OfType<VirtualStateMachine>().Single(m => m.Name == nested.name);
            var unknown = Track(ScriptableObject.CreateInstance<UnsupportedReachabilityBehaviour>());
            if (machineBehaviour) machine.Behaviours = machine.Behaviours.Add(unknown);
            else machine.DefaultState.Behaviours = machine.DefaultState.Behaviours.Add(unknown);
            var controllers = crossController ? new[] { controller, other } : new[] { controller };
            Assert.That(DriverConstantPropagation.Apply(root, controllers), Is.Zero);
            Assert.That(ConstantRead(controller).parameters.Single().type, Is.EqualTo(Change.Copy));
        }

        [TestCase(false)] [TestCase(true)]
        public void DriverConstantsOnlyRunAfterGeneratorsAndRespectTheOption(bool final)
        {
            var fixture = ConstantDriverChain();
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            var report = AnimatorOptimizer.Optimize(root, new[] { controller }, new() { StateLogic = true, ParameterDeclarations = true },
                preservedParameters: new[] { "Output" }, finalParameterDeclarations: final);
            Assert.That(report.FoldedDriverOperations, Is.EqualTo(final ? 1 : 0));
            Assert.That(controller.Parameters.ContainsKey("Scratch"), Is.EqualTo(!final));
            var disabled = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
            Assert.That(AnimatorOptimizer.Optimize(root, new[] { disabled }, new() { ParameterDeclarations = true }, finalParameterDeclarations: true).FoldedDriverOperations, Is.Zero);
        }

        [TestCase(5, false)] [TestCase(20, false)] [TestCase(90, false)]
        [TestCase(5, true)] [TestCase(20, true)] [TestCase(90, true)]
        public void DriverConstantsPreserveNativeEntrySequenceAndOutputs(int fps, bool local)
        {
            var fixture = ConstantDriverChain(true);
            var clone = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var controller = clone.Clone(fixture.source);
            DriverConstantPropagation.Apply(root, new[] { controller });
            var committed = CommitAnimator(controller, root);
            Assert.That(DriverTrace(committed, fps, local), Is.EqualTo(DriverTrace(fixture.source, fps, local)));
        }

        [TestCase(5, 1)] [TestCase(20, 1)] [TestCase(90, 1)]
        [TestCase(5, 2)] [TestCase(20, 2)] [TestCase(90, 2)]
        public void DriverConstantsPreserveMultiplexWireValuesAndTiming(int fps, int protocol)
        {
            if (root.GetComponent<VRCAvatarDescriptor>() == null) root.AddComponent<VRCAvatarDescriptor>();
            var inputs = MultiplexInputs(4, 4, 4);
            for (int i = 0; i < inputs.Length; i++) inputs[i].defaultValue = i % 2;
            var plan = MultiplexPlan(inputs, 32); plan.Protocol = protocol;
            var original = NativeMultiplexController(plan, inputs, active: false);
            var controller = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(original);
            var wires = plan.WireDeclarations().Select(p => p.name).ToArray();
            var report = AnimatorOptimizer.Optimize(root, new[] { controller },
                new() { StateLogic = true, ParameterDeclarations = true, Unreachable = true },
                preservedParameters: wires, observableBinding: (_, _) => false, finalParameterDeclarations: true);
            Assert.That(report.FoldedDriverOperations, Is.GreaterThan(0));
            Assert.That(report.DriverOperations, Is.GreaterThan(0));
            Assert.That(report.ParameterDeclarations, Is.GreaterThan(0));
            var optimized = CommitAnimator(controller, root);
            // Retain the native base layer so the generated transport is really a zero-weight layer.
            foreach (var source in new[] { original, optimized })
            {
                var host = Track(new AnimatorStateMachine()); var idle = Track(host.AddState("Host")); idle.motion = Clip(); host.defaultState = idle;
                source.layers = new[] { new AnimatorControllerLayer { name = "Host", stateMachine = host, defaultWeight = 1 } }.Concat(source.layers).ToArray();
            }
            using var before = new NativeMultiplexPeer(PolicyChild("Before"), original, plan, true);
            using var after = new NativeMultiplexPeer(PolicyChild("After"), optimized, plan, true);
            int publications = 0; string previous = null;
            for (int frame = 0; frame < fps * 30; frame++)
            {
                before.Tick(1f / fps); after.Tick(1f / fps);
                Assert.That(after.State, Is.EqualTo(before.State));
                foreach (string name in wires) Assert.That(after.Read(name), Is.EqualTo(before.Read(name)), name + " at frame " + frame);
                if (after.State != previous && after.State.StartsWith("Mux Publish", StringComparison.Ordinal)) publications++;
                previous = after.State;
            }
            Assert.That(publications, Is.GreaterThan(plan.Batches));
        }

        [Test]
        public void DriverConstantsMatchGeneratedControlFlowTraces()
        {
            var random = new System.Random(710923);
            for (int program = 0; program < 64; program++)
            {
                var fixture = OrderedDriver(); var machine = fixture.source.layers[0].stateMachine;
                fixture.source.AddParameter("Gate", AnimatorControllerParameterType.Bool);
                var states = new List<AnimatorState> { machine.defaultState };
                for (int i = 1; i < 6; i++) { var state = machine.AddState("State " + i); state.motion = Clip(); states.Add(state); }
                foreach (var state in states)
                {
                    var driver = state.behaviours.OfType<VRCAvatarParameterDriver>().FirstOrDefault() ?? Track(state.AddStateMachineBehaviour<VRCAvatarParameterDriver>());
                    driver.parameters = new();
                    for (int operation = 0; operation < 3; operation++)
                    {
                        string name = new[] { "Scratch", "Other", "Output" }[random.Next(3)];
                        driver.parameters.Add(random.Next(2) == 0 ? SetOperation(name, random.Next(3)) :
                            CopyOperation(name, new[] { "Scratch", "Other", "Output" }[random.Next(3)]));
                    }
                    ConstantEdge(state, states[random.Next(states.Count)], "Gate", true);
                    ConstantEdge(state, states[random.Next(states.Count)], "Gate", false);
                }
                var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(fixture.source);
                DriverConstantPropagation.Apply(root, new[] { controller });
                var optimized = controller.Layers.First().StateMachine.States.ToDictionary(s => s.State.Name, s => s.State);
                var before = new Dictionary<string, float> { ["Scratch"] = 0, ["Other"] = 0, ["Output"] = 0 };
                var after = new Dictionary<string, float>(before);
                var current = machine.defaultState;
                for (int step = 0; step < 200; step++)
                {
                    void Run(IEnumerable<VRC_AvatarParameterDriver> drivers, Dictionary<string, float> values)
                    {
                        foreach (var driver in drivers) foreach (var operation in driver.parameters)
                            values[operation.name] = operation.type == Change.Set ? operation.value : values[operation.source];
                    }
                    Run(current.behaviours.OfType<VRC_AvatarParameterDriver>(), before);
                    Run(optimized[current.name].Behaviours.OfType<VRC_AvatarParameterDriver>(), after);
                    Assert.That(after, Is.EquivalentTo(before), "Program " + program + ", step " + step);
                    current = current.transitions[random.Next(2)].destinationState;
                }
            }
        }

        // Unity evaluates real transitions; SDK callbacks are emulated because the
        // VRChat client, not the editor, executes Parameter Drivers.
        private float[] DriverTrace(AnimatorController controller, int fps, bool local)
        {
            var host = Track(new GameObject("Driver sequence")); var animator = host.AddComponent<Animator>();
            var states = controller.layers[0].stateMachine.states.ToDictionary(s => Animator.StringToHash(s.state.name), s => s.state);
            var graph = PlayableGraph.Create("Driver constant verification");
            try
            {
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var playable = AnimatorControllerPlayable.Create(graph, controller);
                AnimationPlayableOutput.Create(graph, "Output", animator).SetSourcePlayable(playable); graph.Play();
                playable.SetBool("IsLocal", local); var values = new List<float>(); int previous = 0;
                for (int frame = 0; frame < fps * 3; frame++)
                {
                    graph.Evaluate(1f / fps); int hash = playable.GetCurrentAnimatorStateInfo(0).shortNameHash;
                    if (hash != previous)
                    {
                        previous = hash;
                        foreach (var driver in states[hash].behaviours.OfType<VRC_AvatarParameterDriver>())
                        {
                            if (driver.localOnly && !local) continue;
                            foreach (var operation in driver.parameters)
                                playable.SetFloat(operation.name, operation.type == Change.Copy ? playable.GetFloat(operation.source) : operation.value);
                        }
                    }
                    values.Add(hash); values.Add(playable.GetFloat("Output"));
                }
                if (local) Assert.That(playable.GetFloat("Output"), Is.EqualTo(1));
                return values.ToArray();
            }
            finally { graph.Destroy(); }
        }
    }
}
