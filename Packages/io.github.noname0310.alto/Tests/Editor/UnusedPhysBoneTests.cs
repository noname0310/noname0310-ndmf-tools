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
using Noname.AvatarTools.ParameterPolicy;
using Noname.AvatarTools.Physics;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private ALTOTraceAndOptimizePhysBones UnusedPhysicsSettings()
        {
            if (root.GetComponent<VRCAvatarDescriptor>() == null) MaterialDescriptor();
            var settings = root.AddComponent<ALTOTraceAndOptimizePhysBones>();
            settings.ShareEquivalentColliders = settings.OptimizeIsAnimated = settings.ReplaceUnusedEndBones =
                settings.MergeCompatibleSimulations = settings.RebaseStaticColliderRoots = false;
            return settings;
        }

        private Dictionary<object, VirtualAnimatorController> PhysicsControllers(AnimationClip clip = null) => new()
        {
            [VRCAvatarDescriptor.AnimLayerType.FX] = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(clip ?? Clip()))
        };

        private BuildContext UnusedPhysicsContext()
        {
            var context = new BuildContext(root, null);
            PhysBoneOptimizationPass.Capture(context); PhysBoneOptimizationPass.Prepare(context);
            return context;
        }

        private Mesh PhysicsSkin(Transform used, Transform unused)
        {
            var mesh = Mesh(); mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            mesh.boneWeights = Enumerable.Repeat(new BoneWeight { boneIndex0 = 0, weight0 = 1 }, mesh.vertexCount).ToArray();
            renderer.bones = new[] { used, unused }; renderer.rootBone = root.transform;
            return mesh;
        }

        [Test]
        public void UnusedPhysBoneDefaultsEnableRemovalAndAllowChangingInvisibleGrabCompetition()
        {
            var settings = UnusedPhysicsSettings();
            Assert.That(settings.RemoveUnusedPhysBones, Is.True);
            Assert.That(settings.PreserveGrabbablePhysBones, Is.False);
        }

        [TestCase(false)] [TestCase(true)]
        public void UnusedPhysBoneSdkRegistrationIsMetadataAndRetainedIdsDoNotChange(bool weighted)
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Registered simulation");
            if (weighted) PhysicsSkin(bone.transform, root.transform);
            var descriptor = root.GetComponent<VRCAvatarDescriptor>();
            var registration = new VRC.SDKBase.Network.NetworkIDPair { gameObject = bone.gameObject, ID = 73 };
            var unrelated = new VRC.SDKBase.Network.NetworkIDPair { gameObject = root, ID = 91 };
            descriptor.NetworkIDCollection = new() { registration, unrelated };
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.EqualTo(weighted));
            Assert.That(descriptor.NetworkIDCollection.Contains(registration), Is.EqualTo(weighted));
            Assert.That(descriptor.NetworkIDCollection.Contains(unrelated), Is.True);
            Assert.That(registration.ID, Is.EqualTo(73)); Assert.That(unrelated.ID, Is.EqualTo(91));
        }

        [Test]
        public void UnusedPhysBoneNetworkCleanupRetainsASurvivingNetworkComponentAndItsSerializedTypes()
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Surviving network consumer");
            var types = new List<string> { "Unchanged SDK registration" };
            var registration = new VRC.SDKBase.Network.NetworkIDPair
                { gameObject = bone.gameObject, ID = 79, SerializedTypeNames = types };
            root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection = new() { registration };
            Assert.That(NetworkIdDependencies.RemoveUnusedRegistrations(root, new HashSet<GameObject> { bone.gameObject }), Is.Zero);
            Assert.That(root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection.Single(), Is.SameAs(registration));
            Assert.That(registration.ID, Is.EqualTo(79)); Assert.That(registration.SerializedTypeNames, Is.SameAs(types));
        }

        [Test]
        public void UnusedPhysBoneNetworkCleanupHandlesDestroyedOwnersWithoutRemovingUnrelatedInvalidEntries()
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Deleted network object");
            var owner = bone.gameObject;
            var registration = new VRC.SDKBase.Network.NetworkIDPair { gameObject = owner, ID = 83 };
            var unrelated = new VRC.SDKBase.Network.NetworkIDPair { ID = 97 };
            root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection = new() { registration, unrelated };
            var changed = new HashSet<GameObject> { owner };
            Object.DestroyImmediate(owner);
            Assert.That(NetworkIdDependencies.RemoveUnusedRegistrations(root, changed), Is.EqualTo(1));
            Assert.That(root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection.Single(), Is.SameAs(unrelated));
        }

        [Test]
        public void UnusedPhysBoneRegistrationOutsideTheOwnedDescriptorRemainsAConsumer()
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Other descriptor registration");
            var other = PolicyChild("Other descriptor").AddComponent<VRCAvatarDescriptor>();
            other.NetworkIDCollection = new() { new VRC.SDKBase.Network.NetworkIDPair { gameObject = bone.gameObject, ID = 101 } };
            // Exercise the dependency graph directly: authoring scope capture
            // rejects nested descriptors before this runtime metadata path runs.
            var entries = PhysicsControllers(); var context = new BuildContext(root, null);
            var facts = context.GetState<OptimizationAnalysis>().Avatar(root, entries, null, new HashSet<string>());
            var graphSettings = new ObjectOptimizationState
                { Scope = new OptimizationBuildScope { Root = root.transform }, RuntimeDependenciesOnly = true };
            var graph = AvatarDependencyGraph.Create(root, facts.Index, graphSettings, true,
                references: facts.References, collectiblePhysBones: new HashSet<VRCPhysBone> { bone });
            Assert.That(graph.IsLive(bone), Is.True);
        }

        [TestCase(true)] [TestCase(false)]
        public void UnusedPhysBoneRemovalWorksWithoutObjectOptimizationAndHonorsItsToggle(bool enabled)
        {
            var settings = UnusedPhysicsSettings(); settings.RemoveUnusedPhysBones = enabled;
            var bone = PhysBone("Unused simulation"); var target = bone.transform;
            var context = UnusedPhysicsContext();
            var changes = UnusedPhysBones.Apply(context, PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(bone == null, Is.EqualTo(enabled));
            Assert.That(changes.Count, Is.EqualTo(enabled ? 1 : 0));
            Assert.That(target != null, Is.True, "Hierarchy cleanup is a separate consumer of this proof.");
        }

        [TestCase("Weighted", true)] [TestCase("UnusedPalette", false)]
        [TestCase("Unreadable", true)] [TestCase("RootBone", true)]
        [TestCase("MeshSwap", true)] [TestCase("PaletteSwap", true)]
        public void UnusedPhysBoneSkinningUsesActualWeightsAndEveryPossibleMesh(string mode, bool retained)
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Simulation");
            var staticBone = PolicyChild("Static bone").transform;
            var mesh = PhysicsSkin(mode == "Weighted" ? bone.transform : staticBone, bone.transform);
            var clip = Clip();
            if (mode == "Unreadable") mesh.UploadMeshData(true);
            if (mode == "RootBone") renderer.rootBone = bone.transform;
            if (mode == "MeshSwap")
            {
                var alternate = Track(Object.Instantiate(mesh));
                alternate.boneWeights = Enumerable.Repeat(new BoneWeight { boneIndex0 = 1, weight0 = 1 }, alternate.vertexCount).ToArray();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SkinnedMeshRenderer), "m_Mesh"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = alternate } });
            }
            if (mode == "PaletteSwap") AnimationUtility.SetObjectReferenceCurve(clip,
                EditorCurveBinding.PPtrCurve("", typeof(SkinnedMeshRenderer), "m_Bones.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = bone.transform } });
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(clip), new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.EqualTo(retained));
            Assert.That(renderer.bones.Length, Is.EqualTo(2), "Removing a writer must not silently change the serialized palette.");
        }

        [TestCase("ChildRenderer")] [TestCase("Constraint")]
        [TestCase("ContactSender")] [TestCase("ContactReceiver")]
        [TestCase("GlobalCollider")] [TestCase("OtherSimulation")]
        [TestCase("AuthoringReference")] [TestCase("OutsideScope")]
        [TestCase("PreserveSimulation")] [TestCase("PreserveObject")]
        public void UnusedPhysBoneRetainsIndirectAndPreservedConsumers(string consumer)
        {
            var settings = UnusedPhysicsSettings(); var bone = PhysBone("Simulation");
            var tip = bone.transform.GetChild(0); var context = new BuildContext(root, null);
            if (consumer == "ChildRenderer") PolicyChild("Rigid output", tip).AddComponent<MeshRenderer>();
            if (consumer == "Constraint")
            {
                var visible = PolicyChild("Constrained output"); visible.AddComponent<MeshRenderer>();
                visible.AddComponent<PositionConstraint>().AddSource(new ConstraintSource { sourceTransform = tip, weight = 1 });
            }
            if (consumer == "ContactSender") tip.gameObject.AddComponent<VRCContactSender>();
            if (consumer == "ContactReceiver") tip.gameObject.AddComponent<VRCContactReceiver>().parameter = "Contact";
            if (consumer == "GlobalCollider")
                LocalCollider("Global collider", tip).globalCollision = VRCPhysBoneBase.AdvancedBool.True;
            if (consumer == "OtherSimulation")
            {
                var live = PhysBone("Visible simulation"); PolicyChild("Output", live.transform.GetChild(0)).AddComponent<MeshRenderer>();
                live.colliders.Add(LocalCollider("Moving collider", tip));
            }
            if (consumer == "AuthoringReference") PolicyChild("Authoring reader").AddComponent<DependencyAuthoringFixture>().Target = bone;
            if (consumer == "OutsideScope") settings.ScopeRoot = PolicyChild("Different scope").transform;
            if (consumer == "PreserveSimulation") settings.PreservePhysBones.Add(bone);
            if (consumer == "PreserveObject") context.GetState<ObjectOptimizationState>().ProtectedComponents.Add(ObjectRegistry.GetReference(tip));
            PhysBoneOptimizationPass.Capture(context); PhysBoneOptimizationPass.Prepare(context);
            UnusedPhysBones.Apply(context, PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.True, consumer);
        }

        [TestCase(false)] [TestCase(true)]
        public void UnusedPhysBoneDisabledRendererOnlyKeepsItsSimulationWhenAnimationCanEnableIt(bool animated)
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Simulation");
            var visible = PolicyChild("Optional output", bone.transform.GetChild(0)).AddComponent<MeshRenderer>(); visible.enabled = false;
            var clip = Clip();
            if (animated) AnimationUtility.SetEditorCurve(clip,
                EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(visible.transform, root.transform), typeof(MeshRenderer), "m_Enabled"),
                AnimationCurve.Constant(0, 1, 1));
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(clip), new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.EqualTo(animated));
        }

        [TestCase(false)] [TestCase(true)]
        public void UnusedPhysBoneDependencyCyclesRequireARealOutput(bool observed)
        {
            UnusedPhysicsSettings(); var first = PhysBone("First"); var second = PhysBone("Second");
            first.colliders.Add(LocalCollider("First collider", second.transform.GetChild(0)));
            second.colliders.Add(LocalCollider("Second collider", first.transform.GetChild(0)));
            if (observed) PolicyChild("Visible", second.transform.GetChild(0)).AddComponent<MeshRenderer>();
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(first != null && second != null, Is.EqualTo(observed));
            if (!observed) Assert.That(first == null && second == null, Is.True);
        }

        [TestCase("OutputOnly", true)] [TestCase("Pruned", false)]
        [TestCase("Preserved", true)] [TestCase("Expression", true)]
        [TestCase("External", true)] [TestCase("Animator", true)]
        [TestCase("OnlyUsedSuffixPruned", false)] [TestCase("LateSiblingDeclaration", true)]
        [TestCase("ReintroducedDeclaration", true)]
        public void UnusedPhysBoneParameterOutputsRequireCurrentProofsForEveryOutput(string mode, bool retained)
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Parameter source"); bone.parameter = "Physics";
            var context = UnusedPhysicsContext(); var entries = PhysicsControllers(); var policy = new ResolvedParameterPolicy();
            if (mode == "OnlyUsedSuffixPruned" || mode == "LateSiblingDeclaration")
                context.GetState<ObjectOptimizationState>().PrunedSensorInputs.Add("Physics_IsGrabbed");
            else if (mode != "OutputOnly") context.GetState<ObjectOptimizationState>().PrunedSensorInputs.UnionWith(
                AvatarParameterInputs.PhysBoneSuffixes.Select(s => bone.parameter + s));
            if (mode == "LateSiblingDeclaration" || mode == "ReintroducedDeclaration")
            {
                var source = Controller(Clip());
                source.AddParameter(mode == "LateSiblingDeclaration" ? "Physics_Angle" : "Physics_IsGrabbed", AnimatorControllerParameterType.Float);
                entries[VRCAvatarDescriptor.AnimLayerType.FX] = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(source);
            }
            const string output = "Physics_IsGrabbed";
            if (mode == "Preserved") policy.Preserved.Add(output);
            if (mode == "Expression")
            {
                var parameters = Track(ScriptableObject.CreateInstance<VRCExpressionParameters>());
                parameters.parameters = new[] { new VRCExpressionParameters.Parameter { name = output, networkSynced = false } };
                root.GetComponent<VRCAvatarDescriptor>().expressionParameters = parameters;
            }
            if (mode == "Animator")
            {
                var clip = Clip();
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), output), AnimationCurve.Constant(0, 1, 1));
                entries = PhysicsControllers(clip);
            }
            if (mode == "External") ExternalParameterAccess.Register("Unused physics test", access => access.Readers.Add(n => n == output));
            try { UnusedPhysBones.Apply(context, entries, policy); }
            finally { ExternalParameterAccess.Register("Unused physics test", _ => { }); }
            Assert.That(bone != null, Is.EqualTo(retained));
        }

        [TestCase(false, "Enabled", false)] [TestCase(true, "Enabled", true)]
        [TestCase(true, "Disabled", false)] [TestCase(true, "Animated", true)]
        [TestCase(true, "PermissionFilter", true)] [TestCase(true, "EmptyFilter", false)]
        public void UnusedPhysBoneGrabPreservationUsesEffectiveAndAnimatedPermissions(bool preserve, string mode, bool retained)
        {
            var settings = UnusedPhysicsSettings(); settings.PreserveGrabbablePhysBones = preserve;
            var bone = PhysBone("Grab target"); bone.allowGrabbing = mode == "Enabled" ? VRCPhysBoneBase.AdvancedBool.True : VRCPhysBoneBase.AdvancedBool.False;
            if (mode == "PermissionFilter" || mode == "EmptyFilter")
            {
                bone.allowGrabbing = VRCPhysBoneBase.AdvancedBool.Other;
                bone.grabFilter = new VRCPhysBoneBase.PermissionFilter { allowSelf = mode == "PermissionFilter", allowOthers = false, contentTypes = 0 };
            }
            var clip = Clip();
            if (mode == "Animated") AnimationUtility.SetEditorCurve(clip,
                EditorCurveBinding.FloatCurve(bone.name, typeof(VRCPhysBone), "allowGrabbing"), AnimationCurve.Constant(0, 1, 1));
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(clip), new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.EqualTo(retained));
        }

        [Test]
        public void UnusedPhysBoneRemovalErasesOnlyItsBindingsAndPreservesMotionDuration()
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Unused"); var live = PhysBone("Live");
            PolicyChild("Rigid", live.transform.GetChild(0)).AddComponent<MeshRenderer>();
            var clip = Clip();
            var deadBinding = EditorCurveBinding.FloatCurve(bone.name, typeof(VRCPhysBone), "pull");
            var liveBinding = EditorCurveBinding.FloatCurve(live.name, typeof(VRCPhysBone), "pull");
            AnimationUtility.SetEditorCurve(clip, deadBinding, AnimationCurve.Linear(0, 0.1f, 3, 1));
            AnimationUtility.SetEditorCurve(clip, liveBinding, AnimationCurve.Constant(0, 1, 0.5f));
            var entries = PhysicsControllers(clip);
            var output = entries.Values.Single().AllReachableNodes().OfType<VirtualClip>().Single();
            float duration = MotionAnalysis.EndTime(output);
            UnusedPhysBones.Apply(UnusedPhysicsContext(), entries, new ResolvedParameterPolicy());
            Assert.That(bone == null && live != null, Is.True);
            Assert.That(output.GetFloatCurveBindings().Contains(deadBinding), Is.False);
            Assert.That(output.GetFloatCurveBindings(), Does.Contain(liveBinding));
            Assert.That(MotionAnalysis.EndTime(output), Is.EqualTo(duration));
            Assert.That(AnimationUtility.GetCurveBindings(clip), Does.Contain(deadBinding));
        }

        [Test]
        public void UnusedPhysBoneCaptureIncludesLateGeneratedSimulationsAndRespectsDestroyedMarkers()
        {
            var marker = UnusedPhysicsSettings(); var context = UnusedPhysicsContext();
            Object.DestroyImmediate(marker);
            var generated = PhysBone("Generated");
            UnusedPhysBones.Apply(context, PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(generated == null, Is.True);
        }

        [TestCase("rootTransform")] [TestCase("ignoreTransforms.Array.data[0]")] [TestCase("ignoreOtherPhysBones")]
        public void UnusedPhysBoneDynamicMembershipDoesNotUseAStaticOutputProof(string property)
        {
            UnusedPhysicsSettings(); var outer = PhysBone("Outer"); var inner = PhysBone("Inner", outer.transform);
            var clip = Clip(); var path = AnimationUtility.CalculateTransformPath(outer.transform, root.transform);
            if (property == "ignoreOtherPhysBones") AnimationUtility.SetEditorCurve(clip,
                EditorCurveBinding.FloatCurve(path, typeof(VRCPhysBone), property), AnimationCurve.Linear(0, 0, 1, 1));
            else AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(path, typeof(VRCPhysBone), property),
                new[] { new ObjectReferenceKeyframe { time = 0, value = inner.transform } });
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(clip), new ResolvedParameterPolicy());
            Assert.That(outer != null && inner != null, Is.True);
        }

        [Test]
        public void UnusedPhysBoneRemovalKeepsExcludedSimulationBranchesExcluded()
        {
            UnusedPhysicsSettings(); var outer = PhysBone("Outer"); var inner = PhysBone("Inner", outer.transform);
            outer.ignoreOtherPhysBones = true; outer.ignoreTransforms.Add(inner.transform);
            var ignored = inner.transform;
            PolicyChild("Visible output", outer.transform.GetChild(0)).AddComponent<MeshRenderer>();
            UnusedPhysBones.Apply(UnusedPhysicsContext(), PhysicsControllers(), new ResolvedParameterPolicy());
            Assert.That(outer != null && inner == null, Is.True);
            Assert.That(outer.ignoreTransforms, Is.EqualTo(new[] { ignored }));
            Assert.That(ignored != null, Is.True);
        }

        [Test]
        public void UnusedPhysBoneDeletionVetoDoesNotEraseItsCurvesOrReportProgress()
        {
            UnusedPhysicsSettings(); var bone = PhysBone("Retained by integration");
            var clip = Clip(); var binding = EditorCurveBinding.FloatCurve(bone.name, typeof(VRCPhysBone), "pull");
            AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Linear(0, 0, 1, 1));
            var entries = PhysicsControllers(clip); var context = UnusedPhysicsContext();
            context.GetState<ObjectOptimizationState>().DestroyObject = _ => { };
            var changes = UnusedPhysBones.Apply(context, entries, new ResolvedParameterPolicy());
            Assert.That(bone != null, Is.True);
            Assert.That(changes.Count, Is.Zero);
            Assert.That(entries.Values.Single().AllReachableNodes().OfType<VirtualClip>().Single().GetFloatCurveBindings(), Does.Contain(binding));
        }

        [TestCase(false)] [TestCase(true)]
        public void UnusedPhysBoneFinalFixedPointRemovesTheGrabAndContactSystemOnlyAfterItsOutputDisappears(bool keepOutput)
        {
            Mesh("Motion"); UnusedPhysicsSettings(); ObjectSettings();
            var visible = PolicyChild("Optional visible output").AddComponent<SkinnedMeshRenderer>(); visible.sharedMesh = renderer.sharedMesh;
            var bone = PhysBone("Grab source"); bone.parameter = "Grab";
            var receiver = PolicyChild("Contact source").AddComponent<VRCContactReceiver>(); receiver.parameter = "Touch";
            var clip = StaticCurve(Binding("Motion", visible.name), 70);
            var source = TreeController(("Grab_Stretch", clip), ("Touch", clip));
            var context = ExpressionBuild(null, source);
            var registration = new VRC.SDKBase.Network.NetworkIDPair { gameObject = bone.gameObject, ID = 89 };
            root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection = new() { registration };
            PhysBoneOptimizationPass.Capture(context); PhysBoneOptimizationPass.Prepare(context); ObjectOptimizationPass.Capture(context);
            var entries = new Dictionary<object, VirtualAnimatorController>
            { [VRCAvatarDescriptor.AnimLayerType.FX] = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(source) };
            var objects = context.GetState<ObjectOptimizationState>();
            ObjectOptimizationPass.IncludeConsumers(objects, root, entries);
            if (!keepOutput) Object.DestroyImmediate(visible);
            var policy = new ResolvedParameterPolicy();
            FinalOutputOptimization.Apply(root, entries, policy, new HashSet<string>(), objects,
                new AnimatorOptimizationSettings { StateLogic = true, UnusedParameters = true },
                new ExpressionSettings { Dead = true, Empty = true, LocalParameters = true },
                context.GetState<OptimizationBuildReport>(), o => Track(o), null,
                optimizePhysics: () => PhysBoneOptimizationPass.ApplyFinalChanges(context, entries, policy),
                facts: context.GetState<OptimizationAnalysis>());
            Assert.That(bone != null, Is.EqualTo(keepOutput));
            Assert.That(receiver != null, Is.EqualTo(keepOutput));
            Assert.That(root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection.Contains(registration), Is.EqualTo(keepOutput));
            Assert.That(registration.ID, Is.EqualTo(89));
            if (!keepOutput)
            {
                Assert.That(entries.Values.Single().Parameters.ContainsKey("Grab_Stretch"), Is.False);
                Assert.That(entries.Values.Single().Parameters.ContainsKey("Touch"), Is.False);
            }
        }
    }
}
