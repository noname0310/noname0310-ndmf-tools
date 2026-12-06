using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.runtime;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private static IEnumerable<Type> NdmfHelperTypes() => TypeCache.GetTypesWithAttribute<NDMFInternal>()
            .Where(t => typeof(Component).IsAssignableFrom(t) && !t.IsAbstract &&
                t.Assembly.GetName().Name.StartsWith("nadena.dev.ndmf", StringComparison.Ordinal))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        private static IEnumerable<TestCaseData> NdmfHelperCollectionCases()
        {
            foreach (var type in NdmfHelperTypes())
            foreach (bool runtimeOnly in new[] { false, true })
            foreach (bool active in new[] { false, true })
                yield return new TestCaseData(type, runtimeOnly, active);
        }

        [Test]
        public void NdmfLifecycleCasesIncludePlayModeActivationAndDeduplication()
        {
            var names = NdmfHelperTypes().Select(t => t.FullName).ToArray();
            Assert.That(names, Does.Contain("nadena.dev.ndmf.runtime.AvatarActivator"));
            Assert.That(names, Does.Contain("nadena.dev.ndmf.runtime.AlreadyProcessedTag"));
        }

        [TestCaseSource(nameof(NdmfHelperTypes))]
        public void NdmfLifecycleHelpersDoNotDisableRuntimeAnalysis(Type type)
        {
            var helper = root.AddComponent(type);
            Assert.That(ObjectOptimizationSafety.IsNdmfInternal(helper), Is.True);
            Assert.That(ObjectOptimizationSafety.IsBuildOnly(helper), Is.True);
            Assert.That(ObjectOptimizationSafety.UnsupportedRuntime(root), Is.Null);
            var unknown = root.AddComponent<ParameterPolicySourceFixture>();
            unknown.hideFlags = HideFlags.HideAndDontSave;
            unknown.enabled = false;
            Assert.That(ObjectOptimizationSafety.IsNdmfInternal(unknown), Is.False);
            Assert.That(ObjectOptimizationSafety.UnsupportedRuntime(root), Does.Contain(nameof(ParameterPolicySourceFixture)),
                "A hidden or disabled runtime script must not inherit the helper's safety result.");
        }

        [TestCaseSource(nameof(NdmfHelperCollectionCases))]
        public void NdmfLifecycleHelpersSurviveCollectionWithoutRootingTheirSubtrees(Type type, bool runtimeOnly, bool active)
        {
            var settings = ObjectSettings(); settings.RuntimeDependenciesOnly = runtimeOnly;
            var host = PolicyChild("NDMF helper host"); host.SetActive(active);
            var helper = host.AddComponent(type);
            var dead = PolicyChild("Unobserved child"); dead.transform.SetParent(host.transform);
            var otherDead = PolicyChild("Unobserved sibling");
            CollectObjects(settings);
            Assert.That(helper != null && host != null, Is.True, "NDMF owns the helper's lifecycle, including delayed activation.");
            Assert.That(dead == null && otherDead == null, Is.True, "Build bookkeeping must not disable object collection.");
        }

        [TestCaseSource(nameof(NdmfHelperTypes))]
        public void NdmfLifecycleHelpersAllowBlendShapeBuildPass(Type type)
        {
            var source = Mesh("static", "animated"); renderer.SetBlendShapeWeight(0, 35);
            var helper = root.AddComponent(type);
            var optimizer = root.AddComponent<ALTOTraceAndOptimizeBlendShapes>(); optimizer.PreserveMmdBlendShapes = false;
            var clip = Clip("animated");
            AnimationUtility.SetEditorCurve(clip, Binding("animated"), AnimationCurve.Linear(0, 0, 1, 100));
            var context = ExpressionBuild(null, Controller(clip));
            ALTOPlugin.Capture(context); ALTOPlugin.Apply(context); Track(renderer.sharedMesh);
            var descriptor = root.GetComponent<VRCAvatarDescriptor>();
            TrackControllerAssets((AnimatorController)descriptor.baseAnimationLayers.Single().animatorController);
            Assert.That(renderer.sharedMesh.GetBlendShapeIndex("static"), Is.EqualTo(-1));
            Assert.That(renderer.sharedMesh.GetBlendShapeIndex("animated"), Is.GreaterThanOrEqualTo(0));
            Assert.That(renderer.sharedMesh.vertices[0].x, Is.EqualTo(0.35f).Within(1e-6));
            Assert.That(source.blendShapeCount, Is.EqualTo(2), "Build processing must not mutate the source mesh.");
            Assert.That(helper != null && helper.gameObject == root, Is.True);
        }

        [TestCaseSource(nameof(NdmfHelperTypes))]
        public void NdmfLifecycleHelpersAllowLateSdkCleanupWithoutLosingBuildState(Type type)
        {
            Mesh("Face"); ObjectSettings();
            var dead = PolicyChild("Late unused output");
            var context = ExpressionBuild(null, Controller(Clip())); ObjectOptimizationPass.Capture(context);
            AvatarOutputSdkFinalizer.Begin(root); AvatarOutputSdkFinalizer.Capture(context);
            // The SDK can add bookkeeping after NDMF captures ALTO settings.
            var helper = root.AddComponent(type);
            AvatarOutputSdkFinalizer.Complete(root, o => Track(o));
            TrackControllerAssets((AnimatorController)root.GetComponent<VRCAvatarDescriptor>()
                .baseAnimationLayers.Single().animatorController);
            Assert.That(dead == null, Is.True);
            Assert.That(helper != null && helper.gameObject == root, Is.True);
            Assert.That(AvatarOutputSdkFinalizer.HasSession(context), Is.False);
            AvatarOutputSdkFinalizer.Complete(root, _ => Assert.Fail("The completed session must not run a second time."));
        }

        [TestCase(false)] [TestCase(true)]
        public void NdmfLifecycleBookkeepingDoesNotObserveRuntimeOutputs(bool indirect)
        {
            var settings = ObjectSettings(); settings.RuntimeDependenciesOnly = true;
            var target = PolicyChild("Bookkeeping target"); target.AddComponent<SkinnedMeshRenderer>(); target.SetActive(false);
            var helper = root.AddComponent<NdmfInternalReferenceFixture>(); helper.Reference = target;
            if (indirect) root.AddComponent<ParameterPolicySourceFixture>().ReferencedObject = helper;
            var controller = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(Controller(Clip()));
            var index = AvatarAnimationIndex.Create(root, new Dictionary<object, VirtualAnimatorController>
                { [VRCAvatarDescriptor.AnimLayerType.FX] = controller }, null);
            var graph = AvatarDependencyGraph.Create(root, index, settings, collectObjects: true);
            Assert.That(graph.IsLive(helper), Is.True);
            Assert.That(graph.IsLive(target.transform), Is.False);
            Assert.That(TransformMutationAnalysis.Create(root, index).Mutable.Contains(target.transform), Is.False);
            var initial = InitialPoseReaders.Analyze(root);
            Assert.That(initial.Components.Contains(helper), Is.False);
            Assert.That(initial.Frames.Contains(target.transform), Is.False);
            Assert.That(BlendShapeEffectAnalysis.FindFullVertexReaders(root), Is.Empty);
            if (indirect)
                Assert.That(ObjectOptimizationSafety.UnsupportedRuntime(root), Does.Contain(nameof(ParameterPolicySourceFixture)));
            else
            {
                CollectObjects(settings, controller);
                Assert.That(target == null, Is.True);
                Assert.That(helper != null, Is.True);
            }
        }
    }
}
