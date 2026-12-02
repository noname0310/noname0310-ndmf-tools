using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Expressions;
using Noname.AvatarTools.ObjectOptimization;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase("Active")] [TestCase("DisabledComponent")] [TestCase("AnimatedOwner")]
        [TestCase("AnimatedAncestor")] [TestCase("Inactive")]
        public void StationCollectionUsesHierarchyReachabilityAndPreservesSeatFrames(string mode)
        {
            var settings = ObjectSettings(); var branch = PolicyChild("Feature");
            var owner = PolicyChild("Seat", branch.transform); var station = owner.AddComponent<VRCStation>();
            var enter = PolicyChild("Enter"); var exit = PolicyChild("Exit");
            station.stationEnterPlayerLocation = enter.transform; station.stationExitPlayerLocation = exit.transform;
            var collider = owner.AddComponent<BoxCollider>(); collider.enabled = false;
            if (mode == "DisabledComponent") station.enabled = false;
            if (mode == "Inactive" || mode == "AnimatedOwner") owner.SetActive(false);
            if (mode == "AnimatedAncestor") branch.SetActive(false);
            var clip = mode.StartsWith("Animated", StringComparison.Ordinal)
                ? StaticCurve(EditorCurveBinding.FloatCurve(mode == "AnimatedOwner" ? "Feature/Seat" : "Feature", typeof(GameObject), "m_IsActive"), 1)
                : Clip();
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip));
            Assert.That(ObjectOptimizationSafety.UnsupportedRuntime(root), Is.Null);
            CollectObjects(settings, controller);
            bool keep = mode != "Inactive";
            Assert.That(station != null && collider != null && owner != null && branch != null, Is.EqualTo(keep));
            Assert.That(enter != null && exit != null, Is.EqualTo(keep));
            if (keep) Assert.That(collider.enabled, Is.False, "Do not replace the authored disabled collider with the client's default collider.");
        }

        [TestCase("Component")] [TestCase("Subtree")] [TestCase("OutsideScope")]
        [TestCase("SerializedReader")] [TestCase("ObjectCurve")]
        public void StationCollectionRespectsIndependentReadersAndExplicitPreservation(string reason)
        {
            var settings = ObjectSettings(reason == "OutsideScope" ? PolicyChild("Other scope") : root);
            var owner = PolicyChild("Inactive seat"); var station = owner.AddComponent<VRCStation>(); owner.SetActive(false);
            var collider = owner.AddComponent<BoxCollider>();
            if (reason == "Component") settings.ProtectedComponents.Add(ObjectRegistry.GetReference(station));
            if (reason == "Subtree") settings.ProtectedSubtrees.Add(new OptimizationBuildScope { Root = owner.transform });
            if (reason == "SerializedReader") root.AddComponent<DependencyAuthoringFixture>().Target = station;
            var clip = Clip();
            if (reason == "ObjectCurve")
            {
                root.AddComponent<DependencyAuthoringFixture>();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(DependencyAuthoringFixture), "Target"),
                    new[] { new ObjectReferenceKeyframe { value = station } });
            }
            CollectObjects(settings, new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip)));
            Assert.That(station != null && collider != null && owner != null, Is.True);
        }

        [TestCase("Active")] [TestCase("Inactive")] [TestCase("Disabled")]
        [TestCase("Animated")] [TestCase("Referenced")]
        public void StationSupportDoesNotConfuseIndependentColliderOutputs(string mode)
        {
            var settings = ObjectSettings(); var owner = PolicyChild("Collider"); var collider = owner.AddComponent<BoxCollider>();
            if (mode == "Inactive" || mode == "Referenced") owner.SetActive(false);
            if (mode == "Disabled" || mode == "Animated") collider.enabled = false;
            if (mode == "Referenced") root.AddComponent<DependencyAuthoringFixture>().Target = collider;
            var clip = mode == "Animated" ? StaticCurve(EditorCurveBinding.FloatCurve(owner.name, typeof(BoxCollider), "m_Enabled"), 1) : Clip();
            CollectObjects(settings, new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip)));
            Assert.That(collider != null, Is.EqualTo(mode != "Inactive" && mode != "Disabled"));
        }

        [TestCase(typeof(BoxCollider), false, false, true)]
        [TestCase(typeof(Collider), false, false, true)]
        [TestCase(typeof(BoxCollider), false, true, true)]
        [TestCase(typeof(BoxCollider), true, false, false)]
        [TestCase(typeof(SphereCollider), false, false, false)]
        [TestCase(typeof(Light), false, false, false)]
        public void StationClientGeneratedColliderBindingsRemainObservable(Type type, bool ownCollider, bool childCollider, bool keep)
        {
            var settings = ObjectSettings(); var owner = PolicyChild("Seat"); owner.AddComponent<VRCStation>();
            if (ownCollider) owner.AddComponent<SphereCollider>().enabled = false;
            if (childCollider) PolicyChild("Collider child", owner.transform).AddComponent<SphereCollider>();
            var binding = EditorCurveBinding.FloatCurve(owner.name, type, "m_Enabled");
            var source = StaticCurve(binding, 1);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(source));
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            var outputs = new ExpressionOutputUsage(root, entries, null);
            var clip = controller.AllReachableNodes().OfType<VirtualClip>().Single();
            Assert.That(outputs.IsObservable(clip, binding), Is.EqualTo(keep));
            var report = new AnimatorOptimizationReport();
            MissingAnimationBindings.Apply(new[] { controller }, outputs.IsObservable, report);
            Assert.That(clip.GetFloatCurveBindings().Contains(binding), Is.EqualTo(keep));
            Assert.That(AnimationUtility.GetCurveBindings(source), Has.Member(binding));
            CollectObjects(settings, controller);
            Assert.That(owner != null, Is.True);
        }

        [Test]
        public void StationGeneratedColliderStopsBeingObservableWhenStationIsCollected()
        {
            var settings = ObjectSettings(); var owner = PolicyChild("Seat"); owner.AddComponent<VRCStation>(); owner.SetActive(false);
            var binding = EditorCurveBinding.FloatCurve(owner.name, typeof(BoxCollider), "m_Enabled");
            var clip = StaticCurve(binding, 1);
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip));
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            CollectObjects(settings, controller);
            Assert.That(owner == null, Is.True);
            var outputs = new ExpressionOutputUsage(root, entries, null);
            var report = new AnimatorOptimizationReport();
            MissingAnimationBindings.Apply(new[] { controller }, outputs.IsObservable, report);
            Assert.That(report.MissingBindings, Is.EqualTo(1));
        }

        [TestCase(false)] [TestCase(true)]
        public void StationOccupantControllerIsNotSpecializedAsWearerAnimation(bool sharedController)
        {
            var settings = ObjectSettings(); var owner = PolicyChild("Seat"); var station = owner.AddComponent<VRCStation>();
            var source = StaticCurve(EditorCurveBinding.FloatCurve("Occupant only", typeof(Transform), "m_LocalPosition.x"), 3);
            var occupant = Controller(source); station.animatorController = occupant;
            var descriptor = root.GetComponent<VRCAvatarDescriptor>(); descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new[] { new VRCAvatarDescriptor.CustomAnimLayer
                { type = VRCAvatarDescriptor.AnimLayerType.FX, isDefault = false, animatorController = sharedController ? occupant : Controller(Clip()) } };
            var native = VRChatPlatformAnimatorBindings.Instance.GetInnateControllers(root).Where(c => c.Item2 != null).ToArray();
            Assert.That(native.Length, Is.EqualTo(1), "The station's Sitting override belongs to a different avatar.");
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(native[0].Item2);
            CollectObjects(settings, controller);
            var entries = new Dictionary<object, VirtualAnimatorController> { [VRCAvatarDescriptor.AnimLayerType.FX] = controller };
            MissingAnimationBindings.Apply(new[] { controller }, new ExpressionOutputUsage(root, entries, null).IsObservable, new AnimatorOptimizationReport());
            Assert.That(station.animatorController, Is.SameAs(occupant));
            Assert.That(AnimationUtility.GetCurveBindings(source).Length, Is.EqualTo(1));
            Assert.That(occupant.layers[0].stateMachine.states[0].state.motion, Is.SameAs(source));
        }

        [TestCase(false)] [TestCase(true)]
        public void StationColliderHoistingPreservesTheNativeInteractionHost(bool stationOnParent)
        {
            var owner = PolicyChild("Collider host"); var collider = owner.AddComponent<BoxCollider>();
            (stationOnParent ? root : owner).AddComponent<VRCStation>();
            var clip = Clip(); var context = ExpressionBuild(null, Controller(clip));
            ObjectSettings(); ObjectOptimizationPass.Capture(context);
            var index = FrameIndex(clip); var settings = context.GetState<ObjectOptimizationState>();
            settings.ComponentHoisting = new ComponentHoistingOptions { UnityColliders = true };
            ComponentHoisting.Apply(context, index, AvatarDependencyGraph.Create(root, index, settings, false),
                new StaticTransformProof(root, index, settings), t => AnimationUtility.CalculateTransformPath(t, root.transform));
            Assert.That(collider != null && collider.gameObject == owner, Is.True);
            Assert.That(root.GetComponents<Collider>(), Is.Empty);
        }

        [Test]
        public void StationSeatTransformsAreReadersRatherThanNativePoseWriters()
        {
            ObjectSettings(); var station = PolicyChild("Seat").AddComponent<VRCStation>();
            var enter = PolicyChild("Enter").transform; var exit = PolicyChild("Exit").transform;
            station.stationEnterPlayerLocation = enter; station.stationExitPlayerLocation = exit;
            var writers = TransformMutationAnalysis.NativeWriters(root).ToHashSet();
            Assert.That(writers, Has.No.Member(enter)); Assert.That(writers, Has.No.Member(exit));
            var readers = InitialPoseReaders.Collect(root);
            Assert.That(readers, Has.Member(enter)); Assert.That(readers, Has.Member(exit));
        }
    }
}
