using System.Collections;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using Noname.AvatarTools.ParameterPolicy;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private VRCParentConstraint FollowingParent(Transform input, Transform output, string name = "Parent writer", bool onTarget = false)
        {
            var c = (onTarget ? output.gameObject : PolicyChild(name)).AddComponent<VRCParentConstraint>();
            c.TargetTransform = output; c.Sources.Add(new VRCConstraintSource(input, 1));
            c.PositionAtRest = Vector3.zero; c.RotationAtRest = Vector3.zero;
            c.AffectsPositionX = c.AffectsPositionY = c.AffectsPositionZ = true;
            c.AffectsRotationX = c.AffectsRotationY = c.AffectsRotationZ = true;
            c.enabled = true; c.IsActive = true; c.Locked = true; c.GlobalWeight = 1;
            c.ApplyConfigurationChanges(); return c;
        }

        private int SimplifyParents(ObjectOptimizationState settings,
            Dictionary<object, VirtualAnimatorController> controllers = null, IReadOnlyDictionary<string, string> paths = null)
            => ParentConstraintOptimization.Apply(root, controllers ?? ConstraintControllers(), paths, settings, null, new List<string>());

        private ObjectAnalysisSnapshot ParentTransactionSnapshot(ObjectOptimizationState settings,
            IDictionary<object, VirtualAnimatorController> controllers, bool nativePaths)
        {
            if (nativePaths) return new ObjectAnalysisSnapshot(root, controllers, null, settings, null, null);
            var targets = root.GetComponentsInChildren<Transform>(true)
                .ToDictionary(t => AnimationUtility.CalculateTransformPath(t, root.transform));
            IReadOnlyDictionary<string, string> CurrentPaths() => targets.ToDictionary(e => e.Key,
                e => e.Value != null ? AnimationUtility.CalculateTransformPath(e.Value, root.transform) : null);
            return new ObjectAnalysisSnapshot(root, controllers, CurrentPaths(), settings, null, null,
                currentPaths: CurrentPaths);
        }

        private IDictionary<object, VirtualAnimatorController> RoundedParentControllers(VRCParentConstraint constraint)
        {
            // Equal 2D leaves need the native mixer's roundoff contract. Merely
            // authoring a nearby curve value is not an invariant default proof.
            var clips = Enumerable.Range(0, 5)
                .Select(_ => ConstantConstraintClip(constraint, "GlobalWeight", Vector3.right)).ToArray();
            var source = CounterexampleTwoDimensionalController(BlendTreeType.FreeformCartesian2D, clips);
            DeclareFiniteBlendInputs(source);
            return NumericalVrchatIndex(source, out _).ControllerEntries;
        }

        [TestCase(false, false)] [TestCase(false, true)]
        [TestCase(true, false)] [TestCase(true, true)]
        public void ParentConstraintRebuildsRoundingProofAfterEarlierRemoval(bool atRest, bool nativePaths)
        {
            var inputA = PolicyChild("Source A").transform; var outputA = PolicyChild("Output A").transform;
            var first = FollowingParent(inputA, outputA, "First writer");
            if (atRest) first.GlobalWeight = 0;
            var inputB = PolicyChild("Source B").transform; var outputB = PolicyChild("Output B").transform;
            var second = FollowingParent(inputB, outputB, "Second writer");
            var binding = EditorCurveBinding.FloatCurve(second.name, typeof(VRCParentConstraint), "GlobalWeight");
            var controllers = RoundedParentControllers(second);
            var policy = GeometryPolicy(true); var settings = ObjectSettings();
            var snapshot = ParentTransactionSnapshot(settings, controllers, nativePaths);
            Assert.That(new InvariantComponentSettings(snapshot.Index, snapshot.Index.Reachability, controllers)
                .IsConstant(second), Is.False, "The second candidate must exercise the rounded configuration proof.");
            Assert.That(ParentConstraintOptimization.Apply(root, controllers, snapshot.Index.Paths, settings, null,
                new List<string>(), snapshot: snapshot, commitNativePaths: nativePaths, numericPolicy: policy), Is.EqualTo(2));
            Assert.That(first == null && second == null, Is.True);
            Assert.That(outputA.parent, Is.SameAs(atRest ? root.transform : inputA));
            Assert.That(outputB.parent, Is.SameAs(inputB));
            Assert.That(controllers.Values.Single().AllReachableNodes().OfType<VirtualClip>()
                .SelectMany(c => c.GetFloatCurveBindings()), Has.No.Member(binding));
        }

        [TestCase(false)] [TestCase(true)]
        public void ParentConstraintRechecksNewReadersAfterDeletionCallbacks(bool declined)
        {
            var inputA = PolicyChild("Source A").transform; var outputA = PolicyChild("Output A").transform;
            var first = FollowingParent(inputA, outputA, "First writer"); first.GlobalWeight = 0;
            var inputB = PolicyChild("Source B").transform; var outputB = PolicyChild("Output B").transform;
            var second = FollowingParent(inputB, outputB, "Second writer");
            var binding = EditorCurveBinding.FloatCurve(second.name, typeof(VRCParentConstraint), "GlobalWeight");
            var controllers = RoundedParentControllers(second);
            var policy = GeometryPolicy(true); var settings = ObjectSettings();
            settings.DestroyObject = target =>
            {
                if (target == first)
                {
                    var contact = PolicyChild("New sensor").AddComponent<VRC.SDK3.Dynamics.Contact.Components.VRCContactReceiver>();
                    contact.rootTransform = outputB;
                    if (declined) return;
                }
                UnityEngine.Object.DestroyImmediate(target);
            };
            Assert.That(ParentConstraintOptimization.Apply(root, controllers, null, settings, null, new List<string>(),
                numericPolicy: policy), Is.EqualTo(declined ? 0 : 1));
            Assert.That(first == null, Is.EqualTo(!declined));
            Assert.That(second != null, Is.True, "A newly added sensor must prevent a rounded configuration proof.");
            Assert.That(outputB.parent, Is.SameAs(root.transform));
            Assert.That(controllers.Values.Single().AllReachableNodes().OfType<VirtualClip>()
                .SelectMany(c => c.GetFloatCurveBindings()), Does.Contain(binding));
        }

        [Test]
        public void ParentConstraintSkipsCandidatesDestroyedByAnEarlierCallback()
        {
            var input = PolicyChild("Source").transform;
            var first = FollowingParent(input, PolicyChild("Output A").transform, "First writer"); first.GlobalWeight = 0;
            var second = FollowingParent(input, PolicyChild("Output B").transform, "Second writer");
            var thirdOutput = PolicyChild("Output C").transform;
            var third = FollowingParent(input, thirdOutput, "Third writer");
            var binding = EditorCurveBinding.FloatCurve(third.name, typeof(VRCParentConstraint), "GlobalWeight");
            var controllers = RoundedParentControllers(third);
            var policy = GeometryPolicy(true); var settings = ObjectSettings();
            settings.DestroyObject = target =>
            {
                if (target == first) UnityEngine.Object.DestroyImmediate(second.gameObject);
                UnityEngine.Object.DestroyImmediate(target);
            };
            Assert.That(ParentConstraintOptimization.Apply(root, controllers, null, settings, null, new List<string>(),
                numericPolicy: policy), Is.EqualTo(2));
            Assert.That(first == null && second == null && third == null, Is.True);
            Assert.That(thirdOutput.parent, Is.SameAs(input));
            Assert.That(controllers.Values.Single().AllReachableNodes().OfType<VirtualClip>()
                .SelectMany(c => c.GetFloatCurveBindings()), Has.No.Member(binding));
        }

        [TestCase(false)] [TestCase(true)]
        public void ParentConstraintReparentingRetainsAnimatedDescendantWriters(bool nativePaths)
        {
            var input = PolicyChild("Source").transform;
            var output = PolicyChild("Moved output").transform;
            var first = FollowingParent(input, output, "First writer");
            var child = PolicyChild("Animated child", output).transform;
            var animated = FollowingParent(input, child, onTarget: true);
            var lastOutput = PolicyChild("Last output").transform;
            var last = FollowingParent(input, lastOutput, "Last writer");
            var binding = EditorCurveBinding.FloatCurve("Moved output/Animated child", typeof(VRCParentConstraint), "GlobalWeight");
            var clip = Clip(); AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Linear(0, 0, 1, 1));
            var controllers = ConstraintControllers(clip); var settings = ObjectSettings();
            var snapshot = ParentTransactionSnapshot(settings, controllers, nativePaths);
            Assert.That(ParentConstraintOptimization.Apply(root, controllers, snapshot.Index.Paths, settings, null,
                new List<string>(), snapshot: snapshot, commitNativePaths: nativePaths), Is.EqualTo(2));
            Assert.That(first == null && last == null, Is.True);
            Assert.That(animated != null, Is.True, "Moving the animation target must not hide its changing weight.");
            Assert.That(output.parent, Is.SameAs(input));
            Assert.That(lastOutput.parent, Is.SameAs(input));
            Assert.That(snapshot.Index.ForObject(animated).Any(u => u.Binding.propertyName == "GlobalWeight"), Is.True);
        }

        [TestCase(false)] [TestCase(true)]
        public void ParentConstraintToleratesItsTargetRemovedByDeletionCallback(bool atRest)
        {
            var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            var constraint = FollowingParent(input, output);
            if (atRest) constraint.GlobalWeight = 0;
            var settings = ObjectSettings();
            settings.DestroyObject = target =>
            {
                UnityEngine.Object.DestroyImmediate(output.gameObject);
                UnityEngine.Object.DestroyImmediate(target);
            };
            Assert.That(SimplifyParents(settings), Is.EqualTo(1));
            Assert.That(constraint == null && output == null, Is.True);
        }

        [TestCase(1f)] [TestCase(2f)] [TestCase(0.5f)]
        public void ParentConstraintBecomesParentingWhileItsSourceContinuesMoving(float sourceScale)
        {
            var settings = ObjectSettings(); var input = PolicyChild("Input").transform;
            var output = PolicyChild("Output").transform; input.localScale = Vector3.one * sourceScale;
            var c = FollowingParent(input, output);
            var clip = Clip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Input", typeof(Transform), "m_LocalPosition.x"),
                AnimationCurve.Linear(0, 0, 1, 4));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(c.name, typeof(VRCParentConstraint), "GlobalWeight"),
                AnimationCurve.Constant(0, 1, 1));
            var controllers = ConstraintControllers(clip);
            Assert.That(SimplifyParents(settings, controllers), Is.EqualTo(1));
            Assert.That(c == null, Is.True); Assert.That(output.parent, Is.SameAs(input));
            Assert.That(output.localScale, Is.EqualTo(Vector3.one / sourceScale));
            Assert.That(controllers.Values.SelectMany(v => v.AllReachableNodes()).OfType<VirtualClip>()
                .SelectMany(v => v.GetFloatCurveBindings()).Any(b => b.type == typeof(VRCParentConstraint)), Is.False);
            input.localPosition = new Vector3(2, 3, 4); input.localRotation = Quaternion.Euler(20, 40, 60);
            Assert.That(Vector3.Distance(output.position, input.position), Is.LessThan(0.00001f));
            Assert.That(SimplifyParents(settings, controllers), Is.Zero);
        }

        [TestCase(0f)] [TestCase(1f)] [TestCase(3f)]
        public void ParentConstraintProofUsesRelativeFramesEvenWhenCommonRootIsCollapsedOrNonuniform(float rootScale)
        {
            var settings = ObjectSettings(); root.transform.localScale = new Vector3(rootScale, rootScale * 2, rootScale * 3);
            var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            var c = FollowingParent(input, output);
            Assert.That(SimplifyParents(settings), Is.EqualTo(1)); Assert.That(c == null, Is.True);
            Assert.That(output.parent, Is.SameAs(input));
        }

        [TestCase("PartialWeight")] [TestCase("PartialSource")] [TestCase("MultipleSources")]
        [TestCase("FrozenWorld")] [TestCase("LocalSpace")] [TestCase("PositionOffset")]
        [TestCase("PartialAxes")] [TestCase("NonuniformSource")] [TestCase("NonuniformParent")]
        [TestCase("NegativeScale")] [TestCase("AnimatedScale")] [TestCase("AnimatedTarget")]
        [TestCase("OtherWriter")] [TestCase("ProtectedTarget")] [TestCase("ProtectedConstraint")]
        [TestCase("OutsideScope")] [TestCase("ExternalSource")] [TestCase("Cycle")]
        [TestCase("InitialPose")] [TestCase("CollapsedInitialMismatch")] [TestCase("InactiveSource")]
        [TestCase("AnimatedVisibility")] [TestCase("AnimatedEnabled")] [TestCase("AnimatedWeight")]
        [TestCase("ExternalReader")] [TestCase("ObjectCurve")] [TestCase("NameCollision")]
        [TestCase("AdditiveLayer")] [TestCase("AdditivePlayable")] [TestCase("Events")]
        [TestCase("ConstraintCycle")] [TestCase("AnimatedConstraintCycle")]
        public void ParentConstraintKeepsRelationsThatCannotBeRepresentedByParenting(string condition)
        {
            var settings = ObjectSettings(); var input = PolicyChild("Input").transform;
            var previous = PolicyChild("Previous").transform; var output = PolicyChild("Output", previous).transform;
            var c = FollowingParent(input, output); var clip = Clip();
            switch (condition)
            {
                case "PartialWeight": c.GlobalWeight = 0.5f; break;
                case "PartialSource": c.Sources[0] = new VRCConstraintSource(input, 0.5f); break;
                case "MultipleSources": c.Sources.Add(new VRCConstraintSource(input, 1)); break;
                case "FrozenWorld": c.FreezeToWorld = true; break;
                case "LocalSpace": c.SolveInLocalSpace = true; break;
                case "PositionOffset": var entry = c.Sources[0]; entry.ParentPositionOffset = Vector3.right; c.Sources[0] = entry; break;
                case "PartialAxes": c.AffectsPositionY = false; break;
                case "NonuniformSource": input.localScale = new Vector3(1, 2, 1); break;
                case "NonuniformParent": previous.localScale = new Vector3(1, 2, 1); break;
                case "NegativeScale": input.localScale = -Vector3.one; break;
                case "AnimatedScale": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Input", typeof(Transform), "m_LocalScale.x"), AnimationCurve.Linear(0, 1, 1, 2)); break;
                case "AnimatedTarget": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Previous/Output", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 2)); break;
                case "OtherWriter": output.gameObject.AddComponent<VRCPositionConstraint>(); break;
                case "ProtectedTarget": settings.ProtectedComponents.Add(ObjectRegistry.GetReference(output)); break;
                case "ProtectedConstraint": settings.ProtectedComponents.Add(ObjectRegistry.GetReference(c)); break;
                case "OutsideScope": settings.Scope.Root = output; settings.Scope.OriginalTransforms.Clear(); break;
                case "ExternalSource": var outside = Track(new GameObject("Outside")); SceneManager.MoveGameObjectToScene(outside, scene); c.Sources[0] = new VRCConstraintSource(outside.transform, 1); break;
                case "Cycle": input.SetParent(output, false); break;
                case "InitialPose": output.localPosition = Vector3.right; break;
                case "CollapsedInitialMismatch": root.transform.localScale = Vector3.zero; output.localPosition = Vector3.right; break;
                case "InactiveSource": input.gameObject.SetActive(false); break;
                case "AnimatedVisibility": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Input", typeof(GameObject), "m_IsActive"), AnimationCurve.Linear(0, 1, 1, 0)); break;
                case "AnimatedEnabled": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(c.name, typeof(VRCParentConstraint), "m_Enabled"), AnimationCurve.Linear(0, 1, 1, 0)); break;
                case "AnimatedWeight": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(c.name, typeof(VRCParentConstraint), "GlobalWeight"), AnimationCurve.Linear(0, 1, 1, 0)); break;
                case "ExternalReader": PolicyChild("Reader").AddComponent<DependencyAuthoringFixture>().Target = c; break;
                case "ObjectCurve": AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(c.name, typeof(VRCParentConstraint), "TargetTransform"), new[] { new ObjectReferenceKeyframe { time = 0, value = input } }); break;
                case "NameCollision": PolicyChild(output.name, input); break;
                case "AdditiveLayer": case "AdditivePlayable": AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(c.name, typeof(VRCParentConstraint), "GlobalWeight"), AnimationCurve.Constant(0, 0, 1)); break;
                case "Events": AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0, functionName = "ModifyParent" } }); break;
                case "ConstraintCycle": case "AnimatedConstraintCycle":
                    var sourceWriter = input.gameObject.AddComponent<VRCPositionConstraint>();
                    sourceWriter.Sources.Add(new VRCConstraintSource(condition == "ConstraintCycle" ? output : previous, 1));
                    if (condition == "AnimatedConstraintCycle") AnimationUtility.SetObjectReferenceCurve(clip,
                        EditorCurveBinding.PPtrCurve("Input", typeof(VRCPositionConstraint), "Sources.source0.SourceTransform"),
                        new[] { new ObjectReferenceKeyframe { time = 0, value = output } });
                    break;
            }
            var controllers = ConstraintControllers(clip);
            if (condition == "AdditiveLayer") controllers.Values.Single().Layers.First().BlendingMode = AnimatorLayerBlendingMode.Additive;
            if (condition == "AdditivePlayable") controllers = new() { [VRCAvatarDescriptor.AnimLayerType.Additive] = controllers.Values.Single() };
            var before = output.parent; var matrix = output.localToWorldMatrix;
            Assert.That(SimplifyParents(settings, controllers), Is.Zero);
            Assert.That(c != null, Is.True); Assert.That(output.parent, Is.SameAs(before));
            Assert.That(output.localToWorldMatrix, Is.EqualTo(matrix));
        }

        [TestCase(false)] [TestCase(true)]
        public void ZeroWeightParentConstraintRequiresItsRestPoseToMatchTheExistingLocalPose(bool matches)
        {
            var settings = ObjectSettings(); var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            var c = FollowingParent(input, output); c.GlobalWeight = 0;
            if (!matches) c.PositionAtRest = Vector3.right;
            var clip = Clip(); AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(c.name,
                typeof(VRCParentConstraint), "GlobalWeight"), AnimationCurve.Constant(0, 1, 0));
            var previous = output.parent;
            Assert.That(SimplifyParents(settings, ConstraintControllers(clip)), Is.EqualTo(matches ? 1 : 0));
            Assert.That(c == null, Is.EqualTo(matches)); Assert.That(output.parent, Is.SameAs(previous));
            Assert.That(output.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void ParentingUpdatesDescendantAnimationPathsThroughTheSharedNdmfService()
        {
            var settings = ObjectSettings(); var marker = settings.Component;
            marker.RemoveUnusedObjects = marker.RemoveUnusedTransformOutputs = marker.PruneUnusedSensorParameters = false;
            var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            var child = PolicyChild("Animated child", output);
            FollowingParent(input, output);
            var clip = Clip(); AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Output/Animated child", typeof(GameObject), "m_IsActive"), AnimationCurve.Linear(0, 0, 1, 1));
            var descriptor = root.GetComponent<VRCAvatarDescriptor>(); descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new[] { new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.FX, animatorController = Controller(clip) } };
            descriptor.specialAnimationLayers = System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            var context = new BuildContext(root, null); ObjectOptimizationPass.Capture(context);
            ObjectOptimizationPass.ApplyFinal(context);
            Assert.That(output.parent, Is.SameAs(input));
            var paths = descriptor.baseAnimationLayers.Single().animatorController.animationClips.SelectMany(AnimationUtility.GetCurveBindings)
                .Where(b => b.type == typeof(GameObject) && b.propertyName == "m_IsActive").Select(b => b.path).ToArray();
            Assert.That(paths, Does.Contain("Input/Output/Animated child"));
            Assert.That(child.transform.parent, Is.SameAs(output));
        }

        [TestCase(true)] [TestCase(false)]
        public void NativeParentConstraintAndParentingAgreeThroughMotionAndAvatarScaling(bool onTarget)
        {
            var originalScene = SceneManager.GetActiveScene(); var path = AssetDatabase.GUIDToAssetPath("4e3531870ac74a99b7804047f9db1d96");
            Assert.That(SceneManager.GetSceneByPath(path).isLoaded, Is.False);
            var nativeScene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive); SceneManager.MoveGameObjectToScene(root, nativeScene);
            try
            {
                var settings = ObjectSettings(); var input = PolicyChild("Input").transform; input.localScale = Vector3.one * 2;
                var previous = PolicyChild("Previous").transform;
                var output = PolicyChild("Output", previous).transform; var control = PolicyChild("Control", previous).transform;
                var c = FollowingParent(input, output, onTarget: onTarget); var reference = FollowingParent(input, control, "Reference writer", onTarget: onTarget);
                settings.ProtectedComponents.Add(ObjectRegistry.GetReference(reference));
                input.localPosition = new Vector3(1, 2, 3); input.localRotation = Quaternion.Euler(20, 40, 10);
                EvaluateNativeConstraints(c, reference);
                Assert.That(Vector3.Distance(control.position, input.position), Is.LessThan(0.00001f),
                    "Native SDK evaluation must run; owner=" + reference.transform.position + ", enabled=" + reference.enabled + ", active=" + reference.IsActive);
                Assert.That(SimplifyParents(settings), Is.EqualTo(1)); Assert.That(c == null, Is.True);
                Assert.That(output.parent, Is.SameAs(input));
                foreach (var scale in new[] { Vector3.one, Vector3.one * 2.5f, new Vector3(2, 3, 4) })
                {
                    root.transform.localScale = scale; root.transform.localRotation = Quaternion.Euler(25, 40, 15);
                    input.localPosition += Vector3.one; input.localRotation *= Quaternion.Euler(35, 20, 70);
                    previous.localRotation *= Quaternion.Euler(15, 25, 35);
                    EvaluateNativeConstraints();
                    Assert.That(Vector3.Distance(control.position, input.position), Is.LessThan(0.00001f));
                    for (int i = 0; i < 16; i++) Assert.That(output.localToWorldMatrix[i], Is.EqualTo(control.localToWorldMatrix[i]).Within(0.00001f));
                }
            }
            finally
            {
                SceneManager.MoveGameObjectToScene(root, scene);
                if (originalScene.IsValid() && originalScene.isLoaded) SceneManager.SetActiveScene(originalScene);
                EditorSceneManager.CloseScene(nativeScene, true);
            }
        }

        [TestCase(false)] [TestCase(true)]
        public void NativeSdkParentSubstitutionRelocatesAnimatedChildrenAfterConstantNormalization(bool changedWeight)
        {
            InNativeConstraintScene(() =>
            {
                Mesh("Shape"); var settings = ObjectSettings(); settings.RemoveRedundantConstraints = true;
                var input = PolicyChild("Input").transform;
                var output = PolicyChild("Output").transform; var control = PolicyChild("Control").transform;
                var child = PolicyChild("Animated child", output).transform;
                var referenceChild = PolicyChild("Reference child", control).transform;
                var constraint = FollowingParent(input, output); var reference = FollowingParent(input, control, "Reference writer");
                settings.ProtectedComponents.Add(ObjectRegistry.GetReference(reference));
                if (changedWeight) constraint.GlobalWeight = .5f;
                var clip = Clip();
                foreach (var target in new[] { input, child, referenceChild })
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(
                        AnimationUtility.CalculateTransformPath(target, root.transform), typeof(Transform), "m_LocalPosition.x"),
                        AnimationCurve.Linear(0, 0, .3f, .7f));
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(constraint.name, typeof(VRCParentConstraint), "GlobalWeight"),
                    AnimationCurve.Constant(0, .3f, 1));
                var source = Controller(clip);
                EvaluateNativeConstraints(constraint, reference);
                var before = new List<Vector3>();
                SampleFrozen(source, (p, frame) => { }, 24, () =>
                {
                    constraint.ApplyConfigurationChanges(); EvaluateNativeConstraints();
                    before.Add(child.position);
                    Assert.That(Vector3.Distance(child.position, referenceChild.position), Is.LessThan(1e-5f));
                    return 0;
                });
                Assert.That(before.Distinct().Count(), Is.GreaterThan(2), "Native animation and the solver must move the fixture");
                input.localPosition = output.localPosition = control.localPosition = child.localPosition = referenceChild.localPosition = Vector3.zero;
                constraint.GlobalWeight = changedWeight ? .5f : 1;
                constraint.ApplyConfigurationChanges();
                var index = ConstantOutputIndex(source, out var controller);
                root.AddComponent<ALTOOptimizationPolicy>().AllowInitialValueChanges = true;
                var context = new BuildContext(root, null); OptimizationPolicy.Capture(context);
                var report = new OptimizationBuildReport();
                void Apply() => FinalOutputOptimization.Apply(root, index.ControllerEntries, new ResolvedParameterPolicy(), new HashSet<string>(),
                    settings, null, null, report, _ => { }, null, initialization: context.GetState<OptimizationPolicy>());
                Apply();
                Assert.That(constraint == null, Is.True); Assert.That(output.parent, Is.SameAs(input));
                var built = CommitAnimator(controller, root);
                Assert.That(built.animationClips.SelectMany(AnimationUtility.GetCurveBindings).Select(b => b.path),
                    Does.Contain("Input/Output/Animated child").And.Not.Contain("Output/Animated child"));
                var after = new List<Vector3>();
                SampleFrozen(built, (p, frame) => { }, 24, () =>
                {
                    EvaluateNativeConstraints(); after.Add(child.position);
                    Assert.That(Vector3.Distance(child.position, referenceChild.position), Is.LessThan(1e-5f));
                    return 0;
                });
                for (int frame = 0; frame < before.Count; frame++) Assert.That(Vector3.Distance(before[frame], after[frame]), Is.LessThan(1e-5f));
                Apply(); Assert.That(output.parent, Is.SameAs(input), "The completed native relocation is idempotent");
                Assert.That(AnimationUtility.GetCurveBindings(clip).Select(b => b.path), Does.Contain("Output/Animated child"), "Source clips remain immutable");
            });
        }

        [TestCase("UnresolvedDestination")] [TestCase("Mask")] [TestCase("NestedAnimator")]
        [TestCase("DuplicateSource")] [TestCase("BehaviourDestination")]
        public void SdkParentSubstitutionRetainsUnprovedPathInterfaces(string reason)
        {
            var settings = ObjectSettings(); var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            var child = PolicyChild("Child", output); var constraint = FollowingParent(input, output);
            var clip = StaticCurve(EditorCurveBinding.FloatCurve("Output/Child", typeof(GameObject), "m_IsActive"), 1);
            if (reason == "UnresolvedDestination") AnimationUtility.SetEditorCurve(clip,
                EditorCurveBinding.FloatCurve("Input/Output/Child", typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, .3f, 0));
            if (reason == "NestedAnimator") child.AddComponent<Animator>();
            if (reason == "DuplicateSource") PolicyChild("Child", output);
            var source = Controller(clip);
            if (reason == "Mask")
            {
                var mask = Track(new AvatarMask()); mask.transformCount = 1;
                mask.SetTransformPath(0, "Output"); mask.SetTransformActive(0, false);
                var layers = source.layers; layers[0].avatarMask = mask; source.layers = layers;
            }
            if (reason == "BehaviourDestination")
            {
                var audio = source.layers[0].stateMachine.defaultState.AddStateMachineBehaviour<VRCAnimatorPlayAudio>(); Track(audio);
                audio.SourcePath = "Input/Output/Child";
            }
            var index = ConstantOutputIndex(source, out var controller);
            Assert.That(ParentConstraintOptimization.Apply(root, index.ControllerEntries, null, settings, null,
                new List<string>(), commitNativePaths: true), Is.Zero);
            Assert.That(constraint != null, Is.True); Assert.That(output.parent, Is.SameAs(root.transform));
            Assert.That(controller.AllReachableNodes().OfType<VirtualClip>().SelectMany(c => c.GetFloatCurveBindings()).Select(b => b.path),
                Does.Contain("Output/Child"));
        }

        [Test]
        public void SdkParentSubstitutionRelocatesSdkBehaviourPathsWithoutEditingSourceBehaviour()
        {
            var settings = ObjectSettings(); var input = PolicyChild("Input").transform; var output = PolicyChild("Output").transform;
            PolicyChild("Audio", output).AddComponent<AudioSource>(); var constraint = FollowingParent(input, output);
            var source = Controller(Clip());
            var behaviour = source.layers[0].stateMachine.defaultState.AddStateMachineBehaviour<VRCAnimatorPlayAudio>(); Track(behaviour);
            behaviour.SourcePath = "Output/Audio";
            var index = ConstantOutputIndex(source, out var controller);
            Assert.That(ParentConstraintOptimization.Apply(root, index.ControllerEntries, null, settings, null,
                new List<string>(), commitNativePaths: true), Is.EqualTo(1));
            Assert.That(constraint == null, Is.True); Assert.That(output.parent, Is.SameAs(input));
            Assert.That(ParameterSpecialization.Behaviours(controller.AllReachableNodes()).OfType<VRC_AnimatorPlayAudio>().Single().SourcePath,
                Is.EqualTo("Input/Output/Audio"));
            Assert.That(behaviour.SourcePath, Is.EqualTo("Output/Audio"));
        }
    }
}
