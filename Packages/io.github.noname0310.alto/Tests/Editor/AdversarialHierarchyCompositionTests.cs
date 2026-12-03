using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase(false)] [TestCase(true)]
        public void AdversarialHierarchyCompositionKeepsPriorPathEditsAcrossIntegrationBoundaries(bool collision)
        {
            var first = PolicyChild("First frame"); var second = PolicyChild("Second frame");
            var left = PolicyChild(collision ? "Lamp" : "Left lamp", first.transform).AddComponent<Light>();
            var right = PolicyChild(collision ? "Lamp" : "Right lamp", second.transform).AddComponent<Light>();
            var clip = Clip();
            var leftBinding = EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(left.transform, root.transform), typeof(Light), "m_Intensity");
            var rightBinding = EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(right.transform, root.transform), typeof(Light), "m_Intensity");
            AnimationUtility.SetEditorCurve(clip, leftBinding, AnimationCurve.Constant(0, 1, 3));
            AnimationUtility.SetEditorCurve(clip, rightBinding, AnimationCurve.Constant(0, 1, 7));
            var index = FrameIndex(clip); var settings = RelocationSettings();
            settings.DestroyObject = value => UnityEngine.Object.DestroyImmediate(value);
            Assert.That(Flatten(settings, index), Is.EqualTo(2), "Rechecking an integration hook must retain valid optimization.");
            var built = CommitAnimator(index.Controllers.Single(), PolicyChild("Serialization target"));
            left.intensity = right.intensity = 0;
            built.animationClips.Single().SampleAnimation(root, 0);
            Assert.That(left.intensity, Is.EqualTo(3)); Assert.That(right.intensity, Is.EqualTo(7));
            Assert.That(AnimationUtility.GetCurveBindings(clip), Is.EquivalentTo(new[] { leftBinding, rightBinding }));
        }

        [TestCase(false)] [TestCase(true)]
        public void AdversarialHierarchyCompositionRechecksWritersAddedDuringDestruction(bool decline)
        {
            var first = PolicyChild("First frame");
            PolicyChild("First lamp", first.transform).AddComponent<Light>();
            var second = PolicyChild("Second frame");
            PolicyChild("Second lamp", second.transform).AddComponent<Light>();
            var source = PolicyChild("Runtime source").transform;
            var settings = RelocationSettings(); bool injected = false;
            settings.DestroyObject = value => {
                if (value == second)
                {
                    var writer = root.AddComponent<VRCPositionConstraint>(); writer.TargetTransform = first.transform;
                    writer.IsActive = true; writer.Locked = true; writer.GlobalWeight = 1;
                    writer.Sources.Add(new VRCConstraintSource(source, 1));
                    injected = true;
                    if (decline) return;
                }
                UnityEngine.Object.DestroyImmediate(value);
            };
            Flatten(settings, FrameIndex());
            Assert.That(injected, Is.True);
            Assert.That(first != null, Is.True, "A newly constrained frame is no longer static.");
            Assert.That(second == null, Is.EqualTo(!decline));
            Assert.That(root.GetComponent<VRCPositionConstraint>().TargetTransform, Is.SameAs(first.transform));
        }

        [TestCase(false)] [TestCase(true)]
        public void AdversarialHierarchyCompositionToleratesDestructionOfRelocatedDescendants(bool decline)
        {
            var frame = PolicyChild("Frame");
            var child = PolicyChild("Lamp", frame.transform).AddComponent<Light>();
            var settings = RelocationSettings();
            settings.DestroyObject = value => {
                UnityEngine.Object.DestroyImmediate(child.gameObject);
                if (!decline) UnityEngine.Object.DestroyImmediate(value);
            };
            Assert.DoesNotThrow(() => Flatten(settings, FrameIndex()));
            Assert.That(child == null, Is.True);
            Assert.That(frame == null, Is.EqualTo(!decline));
        }

        [TestCase(false, false, "None")] [TestCase(false, true, "None")]
        [TestCase(true, false, "None")] [TestCase(true, true, "None")]
        [TestCase(false, false, "Protected")] [TestCase(false, true, "Protected")]
        [TestCase(true, false, "Protected")] [TestCase(true, true, "Protected")]
        [TestCase(false, false, "Missing")] [TestCase(false, true, "Missing")]
        [TestCase(true, false, "Missing")] [TestCase(true, true, "Missing")]
        public void AdversarialHierarchyCompositionPreservesSharedClipRootsAndObjectKeys(bool shared, bool collision, string boundary)
        {
            var hosts = new[] { PolicyChild("Left"), PolicyChild("Right") };
            var animators = hosts.Select(h => h.AddComponent<Animator>()).ToArray();
            var frames = hosts.Select(h => PolicyChild("Frame", h.transform)).ToArray();
            var lamps = frames.Select(h => PolicyChild("Lamp", h.transform).AddComponent<Light>()).ToArray();
            var sentinels = hosts.Select(h => PolicyChild(collision ? "Lamp" : "Sentinel", h.transform).AddComponent<Light>()).ToArray();
            var materials = new[] { Track(new Material(Shader.Find("Hidden/Noname/Assembly Vertex Inputs"))),
                Track(new Material(Shader.Find("Hidden/Noname/Assembly Vertex Inputs"))) };
            var surfaces = lamps.Select(l => l.gameObject.AddComponent<SkinnedMeshRenderer>()).ToArray();
            foreach (var surface in surfaces) surface.sharedMaterials = new[] { materials[0] };
            var clip = Clip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Frame/Lamp", typeof(Light), "m_Intensity"),
                AnimationCurve.Linear(0, .25f, 1, 3));
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Frame/Lamp", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = materials[0] },
                    new ObjectReferenceKeyframe { time = .5f, value = materials[1] } });
            var secondClip = shared ? clip : Track(UnityEngine.Object.Instantiate(clip));
            var sources = new[] { Controller(clip), Controller(secondClip) };
            var clone = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var controllers = sources.Select(s => clone.Clone(s)).ToArray();
            var entries = new Dictionary<object, VirtualAnimatorController> { [animators[0]] = controllers[0], [animators[1]] = controllers[1] };
            var settings = RelocationSettings(); settings.HoistComponents = false; settings.RemoveUnusedObjects = false;
            if (boundary == "Protected") settings.ProtectedComponents.Add(ObjectRegistry.GetReference(frames[1].transform));
            Light missingSentinel = null;
            if (boundary == "Missing")
            {
                var missing = PolicyChild("Missing root"); var animator = missing.AddComponent<Animator>();
                // The same clip must remain unbound here, even if a relocation
                // would make its new path resolve to this pre-existing lamp.
                missingSentinel = PolicyChild("Lamp", missing.transform).AddComponent<Light>();
                entries.Add(animator, controllers[0]);
            }
            int removed = 0;
            for (int iteration = 0; iteration < 4; iteration++)
            {
                var index = AvatarAnimationIndex.Create(root, entries, null);
                int changed = Flatten(settings, index); removed += changed;
                if (changed == 0) break;
            }
            Assert.That(removed, Is.Zero, "Independent Animator roots currently retain their frames until per-root relocation is proven.");
            var built = controllers.Select(c => CommitAnimator(c, PolicyChild("Serialization target"))).ToArray();
            for (int frame = 0; frame < 5; frame++)
            {
                float time = frame * .2f;
                for (int source = 0; source < hosts.Length; source++)
                {
                    lamps[source].intensity = -1; surfaces[source].sharedMaterial = null;
                    sentinels[source].intensity = 13; sentinels[source].cookie = null;
                    foreach (var motion in built[source].animationClips) motion.SampleAnimation(hosts[source], time);
                    Assert.That(lamps[source].intensity, Is.EqualTo(.25f + 2.75f * time).Within(1e-5));
                    Assert.That(surfaces[source].sharedMaterial, Is.SameAs(materials[time < .5f ? 0 : 1]));
                    Assert.That(sentinels[source].intensity, Is.EqualTo(13)); Assert.That(sentinels[source].cookie, Is.Null);
                }
                if (missingSentinel != null)
                {
                    missingSentinel.intensity = 17; missingSentinel.cookie = null;
                    foreach (var motion in built[0].animationClips) motion.SampleAnimation(missingSentinel.transform.parent.gameObject, time);
                    Assert.That(missingSentinel.intensity, Is.EqualTo(17)); Assert.That(missingSentinel.cookie, Is.Null);
                }
            }
            Assert.That(AnimationUtility.GetCurveBindings(clip).Single().path, Is.EqualTo("Frame/Lamp"));
            Assert.That(AnimationUtility.GetObjectReferenceCurveBindings(clip).Single().path, Is.EqualTo("Frame/Lamp"));
        }
    }
}
