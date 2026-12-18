using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Expressions;
using Noname.AvatarTools.ObjectOptimization;
using Noname.AvatarTools.ParameterLayout;
using Noname.AvatarTools.ParameterPolicy;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using Parameter = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.Parameter;
using ValueType = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.ValueType;
using Flag = VRC.Dynamics.ContactReceiver.AdvancedParameter;
using Mode = VRC.Dynamics.ContactReceiver.ReceiverType;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private VRCContactReceiver TouchReceiver(Mode mode, Flag flags)
        {
            var receiver = PolicyChild("Receiver").AddComponent<VRCContactReceiver>();
            receiver.receiverType = mode;
            receiver.parameter = "Touch";
            receiver.advancedParameters = flags;
            receiver.collisionTags = new() { "Finger", "Palm" };
            return receiver;
        }

        [Test]
        public void AdvancedContactOutputContract([Values] Mode mode)
        {
            var receiver = TouchReceiver(mode, Flag.All);
            var expected = new List<string> {
                "Touch", "Touch_SenderType",
                "Touch_SenderLocalPositionX", "Touch_SenderLocalPositionY", "Touch_SenderLocalPositionZ",
                "Touch_SenderLossyScaleX", "Touch_SenderLossyScaleY", "Touch_SenderLossyScaleZ",
                "Touch_SenderVelocityX", "Touch_SenderVelocityY", "Touch_SenderVelocityZ", "Touch_SenderVelocityMagnitude",
                "Touch_PointSeparation", "Touch_CollisionTag_Finger", "Touch_CollisionTag_Palm"
            };
            if (mode == Mode.Proximity) expected.Add("Touch_ProximitySpeed");
            Assert.That(ContactOutputs.Parameters(receiver), Is.EquivalentTo(expected));
            Assert.That(ParameterFreezeSelection.DirectInputs(root), Is.EquivalentTo(expected));
            receiver.advancedParameters = Flag.None;
            Assert.That(ContactOutputs.Parameters(receiver), Is.EqualTo(new[] { "Touch" }));
            receiver.advancedParameters = Flag.All;
            receiver.separateShaderParameter = "ShaderOnly";
            receiver.writeToMaterials = true;
            receiver.parameter = "";
            Assert.That(ContactOutputs.Parameters(receiver), Is.Empty);
        }

        [Test]
        public void AdvancedContactOnlyTheSelectedOutputCanActivateTheExpression([Values] Mode mode,
            [Values(Flag.SenderType, Flag.CollisionTags, Flag.SenderVelocity, Flag.PointSeparation, Flag.ProximitySpeed)] Flag flag)
        {
            Mesh("a");
            var receiver = TouchReceiver(mode, flag);
            var (name, type, transition, threshold) = flag switch
            {
                Flag.SenderType => ("Touch_SenderType", AnimatorControllerParameterType.Int, AnimatorConditionMode.Equals, 2f),
                Flag.CollisionTags => ("Touch_CollisionTag_Finger", AnimatorControllerParameterType.Bool, AnimatorConditionMode.If, 0f),
                Flag.SenderVelocity => ("Touch_SenderVelocityMagnitude", AnimatorControllerParameterType.Float, AnimatorConditionMode.Greater, .25f),
                Flag.PointSeparation => ("Touch_PointSeparation", AnimatorControllerParameterType.Float, AnimatorConditionMode.Less, -.5f),
                _ => ("Touch_ProximitySpeed", AnimatorControllerParameterType.Float, AnimatorConditionMode.Less, -.1f)
            };
            var fixture = ReachabilityFixture(name);
            fixture.controller.parameters = new[] { new AnimatorControllerParameter { name = name, type = type } };
            Edge(fixture.idle, fixture.face, name, threshold, transition);
            var result = Analyze(fixture.controller);
            Assert.That(result.analysis.FallbackReason, Is.Null);
            Assert.That(HasExpression(result), Is.EqualTo(mode == Mode.Proximity || flag != Flag.ProximitySpeed));
            receiver.advancedParameters = Flag.None;
            Assert.That(HasExpression(Analyze(fixture.controller)), Is.False);
        }

        [Test]
        public void AdvancedContactTagNamesFollowSdkLimitsAndPreserveCase()
        {
            var receiver = TouchReceiver(Mode.Constant, Flag.CollisionTags);
            receiver.collisionTags = new() { "Finger", "finger", "Finger", " ", "" };
            receiver.collisionTags.AddRange(Enumerable.Range(5, 12).Select(i => "Tag" + i));
            var expected = new[] { "Touch", "Touch_CollisionTag_Finger", "Touch_CollisionTag_finger" }
                .Concat(Enumerable.Range(5, 11).Select(i => "Touch_CollisionTag_Tag" + i));
            Assert.That(ContactOutputs.Parameters(receiver), Is.EquivalentTo(expected));
            receiver.parameter = " ";
            Assert.That(ContactOutputs.Parameters(receiver), Is.Empty);
        }

        [Test]
        public void AdvancedContactFilterRejectsPreservedDerivedInputsBeforeRemoval([Values] Mode mode)
        {
            ContactFilter();
            const string input = "Touch_CollisionTag_Finger";
            Policy().PreserveParameters.Names.Add(input);
            var receiver = TouchReceiver(mode, Flag.CollisionTags);
            var sender = PolicyChild("Sender").AddComponent<VRCContactSender>();
            var source = Controller(Clip());
            source.AddParameter(input, AnimatorControllerParameterType.Bool);
            var context = ExpressionBuild(null, source);
            ParameterPolicyPass.Capture(context);
            ParameterPolicyPass.RemoveMarkers(context);
            ContactFilterPass.Capture(context);
            var error = Assert.Throws<InvalidOperationException>(() => ContactFilterPass.Apply(context));
            Assert.That(error.Message, Does.Contain(input));
            Assert.That(sender != null && receiver != null, Is.True);
        }

        [Test]
        public void AdvancedContactSignedDistanceIsNotAnUnsignedEncodingCandidate([Values] Mode mode)
        {
            // Point separation returns -1 when nothing touches the receiver.
            var input = LayoutParameter("Touch_PointSeparation");
            input.saved = false;
            var fixture = PrecisionAvatar(input);
            var receiver = TouchReceiver(mode, Flag.PointSeparation);
            var controller = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(fixture.Controller);
            bool MayConvert() => AvatarDrivenEncodingAnalysis.Analyze(root, new[] { controller }, new[] { input },
                new HashSet<string>(), new HashSet<string>(), new List<string>()).Any(p => p.Name == input.name);
            Assert.That(MayConvert(), Is.False);
            receiver.advancedParameters = Flag.None;
            Assert.That(MayConvert(), Is.True);
        }

        [Test]
        public void AdvancedContactTagsShareAnOutputFlagAndDoNotChangeMaterialContacts([Values] Mode mode)
        {
            Mesh("Face");
            var receiver = TouchReceiver(mode, Flag.All);
            receiver.writeToMaterials = true;
            receiver.writeToMaterialsContactTags = true;
            receiver.separateShaderParameter = "Surface";
            receiver.shaderTargetRenderers = new Renderer[] { renderer };
            var unused = new HashSet<string>(ContactOutputs.Parameters(receiver));
            unused.Remove("Touch");
            unused.Remove("Touch_CollisionTag_Palm");
            Assert.That(ContactOutputs.PruneAdvancedOutputs(receiver, unused), Is.True);
            Assert.That(receiver.advancedParameters, Is.EqualTo(Flag.CollisionTags));
            Assert.That(ContactOutputs.PruneAdvancedOutputs(receiver, unused), Is.False);
            unused.Add("Touch_CollisionTag_Palm");
            Assert.That(ContactOutputs.PruneAdvancedOutputs(receiver, unused), Is.True);
            Assert.That(receiver.HasAnyAdvancedParameters, Is.False);
            Assert.That(receiver.collisionTags, Is.EqualTo(new[] { "Finger", "Palm" }));
            Assert.That(receiver.writeToMaterialsContactTags, Is.True);
            Assert.That(ContactOutputs.Targets(receiver), Is.EqualTo(new[] { renderer }));
            Assert.That(ContactOutputs.Properties(receiver), Does.Contain("_VRChatContact_Data_Surface"));
        }

        [Test]
        public void AdvancedContactEmptyTagListDoesNotKeepAnUnusedGroupOrClearUnknownFlags()
        {
            const Flag unknown = (Flag)(1 << 24);
            Assert.That(Enum.GetValues(typeof(Flag)).Cast<Flag>().Where(f => f != Flag.All)
                .Any(f => (f & unknown) != 0), Is.False, "The fixture requires an unassigned SDK bit.");
            var receiver = TouchReceiver(Mode.Constant, Flag.CollisionTags | Flag.PointSeparation | unknown);
            receiver.collisionTags.Clear();
            Assert.That(ContactOutputs.PruneAdvancedOutputs(receiver, new HashSet<string> { "Touch_PointSeparation" }), Is.True);
            Assert.That(receiver.advancedParameters, Is.EqualTo(unknown));
        }

        [Test]
        public void AdvancedContactUnprovenOutputPreventsReceiverCollection([Values] Mode mode)
        {
            var receiver = TouchReceiver(mode, Flag.SenderType);
            var settings = ObjectSettings();
            var controller = SensorController("Touch");
            settings.InitialReaders.Add("Touch");
            ParameterSpecialization.Apply(new[] { controller }, Constants(controller, "Touch", 0));
            SensorParameterPruning.Apply(root, new[] { controller }, settings, new HashSet<string>(),
                new ExternalParameterAccess(), new List<string>());
            Assert.That(settings.PrunedSensorInputs, Does.Contain("Touch"));
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            UnusedObjectCollection.Apply(root, entries, null, settings, new HashSet<string>(), new List<string>());
            Assert.That(receiver != null, Is.True, "The advanced output alone keeps the receiver alive.");
        }

        [Test]
        public void AdvancedContactSharedDerivedNamePreventsWriterReordering([Values] Mode mode,
            [Values(false, true)] bool shared)
        {
            TouchReceiver(mode, Flag.SenderType);
            var other = PolicyChild("Other receiver").AddComponent<VRCContactReceiver>();
            other.parameter = shared ? "Touch_SenderType" : "Other";
            var context = ExpressionBuild(null, Controller(Clip()));
            ObjectSettings(); ObjectOptimizationPass.Capture(context);
            var index = FrameIndex();
            var settings = context.GetState<ObjectOptimizationState>();
            int moved = ComponentHoisting.Apply(context, index, AvatarDependencyGraph.Create(root, index, settings, false),
                new StaticTransformProof(root, index, settings), t => AnimationUtility.CalculateTransformPath(t, root.transform));
            Assert.That(moved, Is.EqualTo(shared ? 0 : 2));
        }

        [Test]
        public void AdvancedContactFormerReaderCanBeRemovedWithoutExpressionOptimization([Values] Mode mode,
            [Values(false, true)] bool sdk)
        {
            Mesh("Face"); ObjectSettings();
            const string name = "Touch_PointSeparation";
            TouchReceiver(mode, Flag.PointSeparation | Flag.SenderType);
            var face = StaticCurve(Binding("Face"), 70);
            var source = TreeController((name, face));
            var context = ExpressionBuild(null, source);
            ObjectOptimizationPass.Capture(context);
            var input = new CloneContext(VRChatPlatformAnimatorBindings.Instance).Clone(source);
            ObjectOptimizationPass.CaptureConsumers(context, new Dictionary<object, VirtualAnimatorController>
                { [VRCAvatarDescriptor.AnimLayerType.FX] = input });
            Assert.That(context.GetState<ObjectOptimizationState>().InitialReaders, Does.Contain(name));
            if (sdk)
            {
                AvatarOutputSdkFinalizer.Begin(root);
                AvatarOutputSdkFinalizer.Capture(context);
            }
            var descriptor = root.GetComponent<VRCAvatarDescriptor>();
            var layers = descriptor.baseAnimationLayers;
            layers[0].animatorController = Controller(face);
            descriptor.baseAnimationLayers = layers;
            ObjectOptimizationPass.ApplyFinal(context);
            if (sdk)
            {
                AvatarOutputSdkFinalizer.PrepareTransport(root, o => Track(o));
                Assert.That(root.GetComponentsInChildren<VRCContactReceiver>(true).Single().HasAdvancedParameter(Flag.PointSeparation), Is.True);
                AvatarOutputSdkFinalizer.Complete(root, o => Track(o));
            }
            TrackControllerAssets((AnimatorController)descriptor.baseAnimationLayers.Single().animatorController);
            var built = root.GetComponentsInChildren<VRCContactReceiver>(true).Single();
            Assert.That(built.advancedParameters, Is.EqualTo(Flag.SenderType));
            Assert.That(source.parameters.Select(p => p.name), Does.Contain(name));
        }

        [Test]
        public void AdvancedContactPruningRequiresProofForEveryChannel(
            [Values("Unused", "NoEvidence", "External", "Synced", "Disabled", "LateReader", "Protected")] string observer,
            [Values(false, true)] bool sdk)
        {
            Mesh("Face");
            var receiver = TouchReceiver(Mode.OnEnter, Flag.PointSeparation | Flag.SenderVelocity);
            var settings = ObjectSettings().Component;
            settings.PruneUnusedSensorParameters = observer != "Disabled";
            if (observer == "Protected") settings.PreserveComponents.Add(receiver);
            root.AddComponent<ALTOTraceAndOptimizeExpressions>();
            const string speed = "Touch_SenderVelocityMagnitude";
            var names = new[] { "Touch_SenderVelocityX", "Touch_SenderVelocityY", "Touch_SenderVelocityZ", speed };
            var face = StaticCurve(Binding("Face"), 70);
            var source = Controller(face);
            foreach (string name in names) source.AddParameter(name, AnimatorControllerParameterType.Float);
            var context = ExpressionBuild(null, source);
            ObjectOptimizationPass.Capture(context);
            var descriptor = FreezeExpressions(names.Select(n => new Parameter { name = n, valueType = ValueType.Float,
                networkSynced = observer == "Synced" && n == speed }).ToArray());
            var policy = context.GetState<ParameterPolicyState>();
            var input = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(source);
            foreach (var name in names)
                if (observer != "NoEvidence" || name != speed) policy.Constants.Add(name, Constants(input, name, 0)[name]);
            if (sdk)
            {
                AvatarOutputSdkFinalizer.Begin(root);
                ExpressionOptimizationPass.Apply(context);
                AvatarOutputSdkFinalizer.PrepareTransport(root, o => Track(o));
                Assert.That(receiver.HasAdvancedParameter(Flag.SenderVelocity), Is.True, "Late consumers can still be added.");
            }
            if (observer == "LateReader")
            {
                var layers = descriptor.baseAnimationLayers;
                layers[0].animatorController = TreeController((speed, face));
                descriptor.baseAnimationLayers = layers;
            }
            if (observer == "External") ExternalParameterAccess.Register("Contact fixture", a => a.Readers.Add(n => n == speed));
            try
            {
                if (sdk) AvatarOutputSdkFinalizer.Complete(root, o => Track(o));
                else ExpressionOptimizationPass.Apply(context);
            }
            finally { if (observer == "External") ExternalParameterAccess.Register("Contact fixture", _ => { }); }
            TrackControllerAssets((AnimatorController)descriptor.baseAnimationLayers.Single().animatorController);
            var built = root.GetComponentsInChildren<VRCContactReceiver>(true).Single();
            Assert.That(built.parameter, Is.EqualTo("Touch"));
            Assert.That(built.HasAdvancedParameter(Flag.PointSeparation), Is.True, "External-only outputs stay available.");
            Assert.That(built.HasAdvancedParameter(Flag.SenderVelocity), Is.EqualTo(observer != "Unused"));
            Assert.That(descriptor.expressionParameters.parameters.Any(p => p.name == speed), Is.EqualTo(observer != "Unused"));
            Assert.That(source.parameters.Select(p => p.name), Is.EquivalentTo(names));
        }
    }
}
