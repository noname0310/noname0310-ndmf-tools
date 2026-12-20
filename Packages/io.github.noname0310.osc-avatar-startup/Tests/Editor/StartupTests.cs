using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Osc.Tests
{
    public class StartupTests
    {
        private GameObject root, waiting, ready, expired;
        private VRCAvatarDescriptor descriptor;
        private OscAvatarStartup startup;
        private AnimatorController original, built;
        private VRCExpressionParameters originalParameters;
        private PlayableGraph graph;
        private AnimatorControllerPlayable fx;
        private const string Signal = "OSC/Ready";
        private const string Result = "OSC/Ready/StartupState";

        [SetUp]
        public void SetUp()
        {
            root = new GameObject("Avatar");
            root.AddComponent<Animator>().cullingMode = AnimatorCullingMode.AlwaysAnimate;
            descriptor = root.AddComponent<VRCAvatarDescriptor>();
            original = new AnimatorController { name = "FX" };
            original.AddLayer("Original");
            var machine = original.layers[0].stateMachine;
            machine.defaultState = machine.AddState("Original");
            machine.defaultState.motion = new AnimationClip { name = "Existing" };
            descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new[]
            {
                new VRCAvatarDescriptor.CustomAnimLayer
                {
                    type = VRCAvatarDescriptor.AnimLayerType.FX, isDefault = false, animatorController = original
                }
            };
            descriptor.specialAnimationLayers = Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            descriptor.customExpressions = true;
            originalParameters = ScriptableObject.CreateInstance<VRCExpressionParameters>();
            originalParameters.parameters = new[] { new VRCExpressionParameters.Parameter { name = "Existing" } };
            descriptor.expressionParameters = originalParameters;

            startup = Child("Settings").AddComponent<OscAvatarStartup>();
            waiting = Child("Loading");
            ready = Child("Online");
            expired = Child("Offline");
            startup.Targets.Add(new OscAvatarStartup.Target { Object = waiting, Waiting = true, TimedOut = false });
            startup.Targets.Add(new OscAvatarStartup.Target { Object = ready, Ready = true, TimedOut = false });
            startup.Targets.Add(new OscAvatarStartup.Target { Object = expired });
        }

        private GameObject Child(string name)
        {
            var child = new GameObject(name);
            child.transform.SetParent(root.transform);
            return child;
        }

        [TearDown]
        public void TearDown()
        {
            if (graph.IsValid()) graph.Destroy();
            if (descriptor.expressionParameters != originalParameters)
                Object.DestroyImmediate(descriptor.expressionParameters);
            if (built && built != original) Object.DestroyImmediate(built);
            Object.DestroyImmediate(original);
            Object.DestroyImmediate(originalParameters);
            Object.DestroyImmediate(root);
        }

        private void Build()
        {
            var context = new BuildContext(root, null);
            context.ActivateExtensionContextRecursive<AnimatorServicesContext>();
            try { OscAvatarStartupPlugin.Apply(context); }
            finally { context.DeactivateAllExtensionContexts(); }
            built = (AnimatorController)descriptor.baseAnimationLayers[0].animatorController;
        }

        private void Play(bool local = true, bool synced = false)
        {
            startup.Synced = synced;
            Build();
            graph = PlayableGraph.Create("OSC Avatar Startup");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            fx = AnimatorControllerPlayable.Create(graph, built);
            var output = AnimationPlayableOutput.Create(graph, "FX", root.GetComponent<Animator>());
            output.SetSourcePlayable(fx);
            graph.Play();
            fx.SetBool("IsLocal", local);
        }

        private void Frames(int count, float dt = 0.02f)
        {
            for (int i = 0; i < count; i++) graph.Evaluate(dt);
        }

        private void AssertPose(GameObject visible)
        {
            foreach (var obj in new[] { waiting, ready, expired })
                Assert.AreEqual(visible == obj, obj.activeSelf, $"Expected {visible.name}, checking {obj.name}.");
        }

        [Test]
        public void AddsAnUnsavedBoolAndPreservesSourceAssets()
        {
            Build();
            Assert.AreEqual(1, original.layers.Length);
            Assert.AreEqual(1, originalParameters.parameters.Length);
            Assert.AreEqual(2, built.layers.Length);
            Assert.AreEqual(5, built.layers.Last().stateMachine.defaultState.motion.averageDuration, 0.001f);
            Assert.AreEqual("Existing", descriptor.expressionParameters.parameters[0].name);
            var input = descriptor.expressionParameters.parameters.Single(p => p.name == Signal);
            Assert.AreEqual(VRCExpressionParameters.ValueType.Bool, input.valueType);
            Assert.IsFalse(input.saved || input.networkSynced);
            Assert.AreEqual(0, input.defaultValue);
            Assert.AreEqual(0, root.GetComponentsInChildren<OscAvatarStartup>(true).Length);
            AssertPose(waiting);
        }

        [Test]
        public void MissingSignalTimesOutAndLatePulseRestoresReady()
        {
            Play();
            Frames(245);
            AssertPose(waiting);
            Frames(10);
            AssertPose(expired);
            fx.SetBool(Signal, true);
            Frames(1);
            fx.SetBool(Signal, false);
            Frames(300);
            AssertPose(ready);
        }

        [TestCase(0)]
        [TestCase(20)]
        [TestCase(249)]
        [TestCase(250)]
        public void OnePulsePreventsTimeout(int beforePulse)
        {
            Play();
            Frames(beforePulse);
            fx.SetBool(Signal, true);
            Frames(1);
            fx.SetBool(Signal, false);
            for (int i = 0; i < 300; i++)
            {
                Frames(1);
                Assert.IsFalse(expired.activeSelf);
            }
            AssertPose(ready);
        }

        [Test]
        public void LocalOnlyObserversSeeReadyAndNeverTimeOut()
        {
            Play(local: false);
            Frames(320);
            AssertPose(ready);
            Assert.IsFalse(descriptor.expressionParameters.parameters.Any(p => p.name == Result));
        }

        [Test]
        public void DelayedIsLocalStartsTheOwnersTimer()
        {
            Play(local: false);
            Frames(350);
            fx.SetBool("IsLocal", true);
            Frames(10);
            AssertPose(waiting);
            Frames(250);
            AssertPose(expired);
        }

        [Test]
        public void RemoteFollowsTwoBitResultWithoutRunningATimer()
        {
            Play(local: false, synced: true);
            var status = descriptor.expressionParameters.parameters.Single(p => p.name == Result);
            Assert.That(status.networkSynced && !status.saved);
            Assert.AreEqual(2, status.bitWidth);
            fx.SetBool(Signal, true);
            Frames(300);
            AssertPose(waiting);
            foreach (int phase in new[] { 2, 1, 0, 1, 2 })
            {
                fx.SetInteger(Result, phase);
                Frames(3);
                AssertPose(new[] { waiting, ready, expired }[phase]);
            }
            var states = built.layers.Last().stateMachine.states.Select(s => s.state).ToArray();
            foreach (var phase in new[] { ("Ready", 1), ("Timed Out", 2) })
            {
                var state = states.Single(s => s.name == phase.Item1);
                var driver = state.behaviours.OfType<VRCAvatarParameterDriver>().Single();
                Assert.IsTrue(driver.localOnly);
                Assert.AreEqual(Result, driver.parameters.Single().name);
                Assert.AreEqual(phase.Item2, driver.parameters.Single().value);
            }
            Assert.IsFalse(states.Where(s => s.name.StartsWith("Remote")).Any(s => s.behaviours.Length > 0));
        }

        [Test]
        public void NdmfReportsTheLocalSignalAndOptionalResult()
        {
            startup.Synced = true;
            var parameters = ParameterInfo.ForUI.GetParametersForObject(startup.gameObject).ToArray();
            Assert.AreEqual(2, parameters.Length);
            Assert.AreEqual(0, parameters.Single(p => p.OriginalName == Signal).BitUsage);
            Assert.AreEqual(2, parameters.Single(p => p.OriginalName == Result).BitUsage);
            Assert.IsTrue(parameters.All(p => p.Source == startup));
        }

        [Test]
        public void ReservedNamesAndConflictingParametersLeaveTheAvatarUnchanged()
        {
            startup.Parameter = "Existing";
            Build();
            Assert.AreSame(originalParameters, descriptor.expressionParameters);
            Assert.AreEqual(1, built.layers.Length);
            Assert.IsTrue(waiting.activeSelf && ready.activeSelf && expired.activeSelf);
        }

        [Test]
        public void FullNdmfBuildKeepsTheDefaultMenuAndResolvesTheDefaultFx()
        {
            descriptor.baseAnimationLayers = Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            descriptor.customizeAnimationLayers = false;
            descriptor.expressionParameters = null;
            descriptor.customExpressions = false;
            startup.Synced = true;
            using (new OverrideTemporaryDirectoryScope(null)) AvatarProcessor.ProcessAvatar(root);
            Assert.IsTrue(descriptor.customExpressions);
            Assert.IsNotNull(descriptor.expressionsMenu);
            var names = descriptor.expressionParameters.parameters.Select(p => p.name).ToArray();
            CollectionAssert.IsSubsetOf(new[] { "VRCEmote", Signal, Result }, names);
            built = (AnimatorController)descriptor.baseAnimationLayers.Single(l =>
                l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController;
            Assert.That(built.layers.Any(l => l.name.Contains(Signal)));
            Assert.IsFalse(startup);
            AssertPose(waiting);
        }

        [Test]
        public void IndependentSignalsCanUseDifferentDelays()
        {
            var other = root.AddComponent<OscAvatarStartup>();
            other.Parameter = "Other/Ready";
            other.DelaySeconds = 0.5f;
            var indicator = Child("Other");
            other.Targets.Add(new OscAvatarStartup.Target { Object = indicator });
            Play();
            Frames(35);
            AssertPose(waiting);
            Assert.IsTrue(indicator.activeSelf);
            fx.SetBool("Other/Ready", true);
            Frames(300);
            Assert.IsFalse(indicator.activeSelf);
            AssertPose(expired);
        }

        [Test]
        public void PreservesWriteDefaultsOffAndHandlesFilteredTargets()
        {
            original.layers[0].stateMachine.defaultState.writeDefaultValues = false;
            Object.DestroyImmediate(expired);
            Build();
            var states = built.layers.Last().stateMachine.states;
            Assert.IsTrue(states.All(s => !s.state.writeDefaultValues));
            foreach (var state in states)
                Assert.AreEqual(2, UnityEditor.AnimationUtility.GetCurveBindings((AnimationClip)state.state.motion).Length);
        }

        [Test]
        public void DisabledOrEmptyDoesNotGenerateAnything()
        {
            startup.enabled = false;
            root.AddComponent<OscAvatarStartup>().Targets.Add(new OscAvatarStartup.Target());
            Build();
            Assert.AreEqual(1, built.layers.Length);
            Assert.AreSame(originalParameters, descriptor.expressionParameters);
        }

        [Test]
        public void RejectsAnimatedOrRepeatedTargets()
        {
            var ctx = new BuildContext(root, null);
            var services = ctx.ActivateExtensionContextRecursive<AnimatorServicesContext>();
            try
            {
                string Error() => OscAvatarStartupPlugin.Validate(startup, root.transform, services, new HashSet<GameObject>());
                Assert.IsNull(Error());
                startup.Targets.Add(startup.Targets[0]);
                StringAssert.Contains("more than one", Error());
                startup.Targets.RemoveAt(3);
                var controller = services.ControllerContext.Controllers[VRCAvatarDescriptor.AnimLayerType.FX];
                var clip = (VirtualClip)controller.Layers.First().StateMachine.DefaultState.Motion;
                clip.SetFloatCurve("Online", typeof(GameObject), "m_IsActive", AnimationCurve.Constant(0, 1, 0));
                StringAssert.Contains("already toggled", Error());
            }
            finally { ctx.DeactivateAllExtensionContexts(); }
        }

        [TestCase("IsLocal", false)]
        [TestCase("AFK", false)]
        [TestCase("With spaces", false)]
        [TestCase("OSC//Test", false)]
        [TestCase("/avatar/parameters/Ready", false)]
        [TestCase("Test_1/Ready-2.3", true)]
        public void ValidatesSignalName(string name, bool valid) => Assert.AreEqual(valid, StartupParameters.ValidName(name));
    }
}
