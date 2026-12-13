using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [TestCase(0f, 1)]
        [TestCase(.2f, 2)]
        public void AShapeEndpointAndAVisibleGarmentNeedAJointFrameOnlyWhenTheyCanOverlap(float duration, int expected)
        {
            var body = Clothing(0);
            var garment = Clothing(-.001f);
            body.name = "Base";
            garment.name = "Layer";
            body.sharedMesh.AddBlendShapeFrame("Size", 100,
                Enumerable.Repeat(Vector3.forward * .003f, 3).ToArray(), null, null);
            var c = Contact(body, garment);
            var (services, controller, initial) = VirtualFX();
            var layer = controller.Layers.First();
            layer.DefaultWeight = 1;
            var sm = layer.StateMachine;
            initial.SetFloatCurve("Base", typeof(SMR), "blendShape.Size", AnimationCurve.Constant(0, 1, 0));
            initial.SetFloatCurve("Layer", typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 1));
            var changed = VirtualClip.Create("Change");
            changed.SetFloatCurve("Base", typeof(SMR), "blendShape.Size", AnimationCurve.Constant(0, 1, 100));
            changed.SetFloatCurve("Layer", typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 0));
            var target = sm.AddState("Hidden", changed);
            var transition = VirtualStateTransition.Create();
            transition.SetDestination(target);
            transition.Duration = duration;
            transition.ExitTime = null;
            controller.SetParameter("Change", new AnimatorControllerParameter {
                name = "Change", type = AnimatorControllerParameterType.Bool
            });
            transition.Conditions = ImmutableList.Create(new AnimatorCondition {
                parameter = "Change", mode = AnimatorConditionMode.If
            });
            sm.DefaultState.Transitions = ImmutableList.Create(transition);
            var plan = new ContactAnimation(c, root.transform, new[] { body }, new[] { garment }, services);
            Assert.AreEqual(duration > 0, plan.TryOutputGate(garment, 0, plan.Poses[1], out _));
            var solved = Solve(c, services);
            Assert.AreEqual(expected, solved.Shapes);
            Assert.AreEqual(2 - expected, solved.UnreachableCombinations);
            Assert.AreEqual(100, changed.GetFloatCurve(changed.GetFloatCurveBindings().First(b =>
                b.propertyName == "blendShape.Size")).Evaluate(0));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HiddenFitIsRetainedForParticleShapeReaders(bool isEmitter)
        {
            var body = Clothing(0);
            var garment = Clothing(-.001f);
            garment.name = "Layer";
            var c = Contact(body, garment);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("Layer", typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 0));
            if (isEmitter)
            {
                var shape = root.AddComponent<ParticleSystem>().shape;
                shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
                shape.skinnedMeshRenderer = garment;
            }
            var plan = new ContactAnimation(c, root.transform, new[] { body }, new[] { garment }, services);
            int group = plan.Groups[garment];
            Assert.AreNotEqual(0, group);
            var pose = new ContactAnimation.Pose { ForbiddenGates = group };
            Assert.AreEqual(isEmitter, plan.TryOutputGate(garment, 0, pose, out _));
            Assert.IsTrue(plan.TryOutputGate(garment, group, plan.Poses[0], out int gate));
            Assert.AreEqual(isEmitter ? group : 0, gate);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EarlierSuppressionSharesOneLateOverrideAndNeverCopiesTimedTransitions(bool timed)
        {
            var (_, controller, start) = VirtualFX();
            controller.Layers.First().DefaultWeight = 1;
            var flag = "Visible";
            controller.SetParameter(flag, new AnimatorControllerParameter {
                name = flag, type = AnimatorControllerParameterType.Bool
            });
            var layer = controller.AddLayer(LayerPriority.Default, "Earlier");
            layer.DefaultWeight = 1;
            var sm = layer.StateMachine;
            var normal = sm.DefaultState = sm.AddState("On", VirtualClip.Create("Visible"));
            var hide = VirtualClip.Create("Hide");
            var off = sm.AddState("Off", hide);
            normal.WriteDefaultValues = off.WriteDefaultValues = true;
            var t = VirtualStateTransition.Create();
            t.SetDestination(off);
            t.Duration = 0;
            t.ExitTime = timed ? .3f : (float?)null;
            t.Conditions = ImmutableList.Create(new AnimatorCondition { parameter = flag, mode = AnimatorConditionMode.IfNot });
            normal.Transitions = ImmutableList.Create(t);
            var drive = controller.AddLayer(LayerPriority.Default, "Drive");
            drive.DefaultWeight = 1;
            var clip = VirtualClip.Create("Driver");
            drive.StateMachine.DefaultState = drive.StateMachine.AddState("Drive", clip);
            var channel = new AnimatorSwitchAnalysis.Channel(1, new Dictionary<VirtualClip, AnimationCurve> {
                [start] = AnimationCurve.Constant(0, 1, 1), [hide] = AnimationCurve.Constant(0, 1, 0)
            });
            var proof = new BinaryClipAnalysis(root, controller, new[] { controller });
            Assert.IsFalse(proof.TryPlan(new[] { channel }, out _, new[] { clip }));
            var batch = new GeneratedSwitchOverrides(controller);
            for (int i = 0; i < 2; i++)
            {
                bool planned = proof.TryPlan(new[] { channel }, out var placements, new[] { clip }, batch);
                Assert.AreEqual(!timed, planned);
                if (!planned) continue;
                Assert.IsTrue(placements[clip]);
                Assert.IsFalse(placements.ContainsKey(hide));
                var write = placements.Single(p => !p.Value).Key;
                write.SetFloatCurve("Mesh", typeof(SMR), "blendShape.Generated" + i, AnimationCurve.Constant(0, 1, 0));
            }
            Assert.AreEqual(timed ? 0 : 1, batch.Emit("Shared"));
            if (timed) return;
            Assert.AreEqual(4, controller.Layers.Count());
            var replay = controller.Layers.Last().StateMachine;
            var target = replay.DefaultState.Transitions.Single().DestinationState;
            Assert.AreNotSame(off, target);
            Assert.AreEqual(2, ((VirtualClip)target.Motion).GetFloatCurveBindings().Count());
            Assert.IsEmpty(hide.GetFloatCurveBindings());
        }

        [TestCase(true, 1)]
        [TestCase(false, 2)]
        public void GeneratedWritersShareOnlyCompatibleSwitches(bool writeDefaults, int layerCount)
        {
            var (_, controller, origin) = VirtualFX();
            foreach (string name in new[] { "A", "B", "Shown" })
                controller.SetParameter(name, new AnimatorControllerParameter {
                    name = name, type = AnimatorControllerParameterType.Float
                });
            var builder = new GeneratedBlendShapeAnimator(controller, writeDefaults);
            builder.Add("Base", "A0", new[] { "Shown" }, false, "A", 0, 50, 100);
            builder.Add("Base", "A1", new[] { "Shown" }, false, "A", 50, 100, 100);
            builder.Add("Base", "B0", new[] { "Shown" }, false, "B");
            Assert.AreEqual(layerCount, builder.Emit());
            Assert.AreEqual(layerCount + 1, controller.Layers.Count());
            Assert.IsEmpty(origin.GetFloatCurveBindings());
            var ramp = controller.AllReachableNodes().OfType<VirtualBlendTree>().Single(b => b.BlendParameter == "A");
            Assert.AreEqual(3, ramp.Children.Count);
            var clip = (VirtualClip)ramp.Children[1].Motion;
            var curves = clip.GetFloatCurveBindings().ToDictionary(b => b.propertyName, b => clip.GetFloatCurve(b).Evaluate(0));
            Assert.AreEqual(100, curves["blendShape.A0"]);
            Assert.AreEqual(0, curves["blendShape.A1"]);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void SimultaneousGatesShareTheirActualVisibilityClips(bool fade, bool hold)
        {
            var body = Clothing(0);
            body.name = "Surface";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            var c = Contact(body, a, b);
            var (services, controller, start) = VirtualFX();
            controller.Layers.First().DefaultWeight = 1;
            var suppress = new List<VirtualClip>();
            foreach (string name in new[] { "A", "B" })
            {
                var parameter = "Hide" + name;
                controller.SetParameter(parameter, new AnimatorControllerParameter {
                    name = parameter, type = AnimatorControllerParameterType.Bool
                });
                start.SetFloatCurve(name, typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 1));
                var layer = controller.AddLayer(LayerPriority.Default, name);
                layer.DefaultWeight = 1;
                var sm = layer.StateMachine;
                var normal = sm.DefaultState = sm.AddState("Visible", VirtualClip.Create(name + " visible"));
                normal.WriteDefaultValues = !hold;
                var hide = VirtualClip.Create(name + " hidden");
                suppress.Add(hide);
                hide.SetFloatCurve(name, typeof(SMR), "m_Enabled", AnimationCurve.Constant(0, 1, 0));
                var hidden = sm.AddState("Hidden", hide);
                hidden.WriteDefaultValues = !hold;
                var edge = VirtualStateTransition.Create();
                edge.SetDestination(hidden);
                edge.Duration = fade ? .1f : 0;
                edge.ExitTime = null;
                edge.Conditions = ImmutableList.Create(new AnimatorCondition {
                    parameter = parameter, mode = AnimatorConditionMode.If
                });
                normal.Transitions = ImmutableList.Create(edge);
            }
            var solved = Solve(c, services);
            Assert.AreEqual(3, solved.Shapes);
            if (fade || hold)
            {
                Assert.Greater(solved.GeneratedLayers, 0);
                return;
            }
            Assert.AreEqual(0, solved.GeneratedLayers);
            Assert.AreEqual(2, controller.Parameters.Count);
            var joint = start.GetFloatCurveBindings().Single(x => x.propertyName == "blendShape.__MFD_0_3_0");
            Assert.AreEqual(100, start.GetFloatCurve(joint).Evaluate(0));
            foreach (var clip in suppress)
                Assert.AreEqual(0, clip.GetFloatCurve(joint).Evaluate(0));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ProjectionRetainsOnlyUnchangedContacts(bool refine)
        {
            var body = Clothing(0);
            var garment = Clothing(-.002f);
            var c = Contact(body, garment);
            var rig = new ContactRig(root.transform, c);
            var inner = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
            GarmentFit Fit(GarmentFit previous) =>
                new GarmentFit(new ContactSurface(new SurfaceGraph(garment), garment, rig, c, false, null),
                               new[] { inner }, c, 0, previous?.Field);
            var fit = Fit(null);
            var reference = new ContactProjection(inner, fit, c, refine);
            var first = SurfaceContact.Find(inner, fit, c, refine, reference);
            var replay = SurfaceContact.Find(inner, Fit(fit), c, refine, reference);
            Assert.Greater(replay.ReusedFaces, 0);
            CollectionAssert.AreEqual(first.Planes, replay.Planes);
            CollectionAssert.AreEquivalent(first.Depth, replay.Depth);
            var cache = new ContactPressureCache();
            var original = cache.Solve(0, 0, true, inner, new List<SurfaceContact> { first }, c, true);
            if (!refine)
            {
                original.Delta[0] = Vector3.right;
                var copy = cache.Solve(0, 0, false, inner, new List<SurfaceContact> { replay }, c, true);
                Assert.AreEqual(1, cache.Hits);
                Assert.AreNotEqual(Vector3.right, copy.Delta[0]);
            }
            foreach (float x in new[] { 2f, .03f })
            {
                garment.sharedMesh.vertices = body.sharedMesh.vertices.Select(p => p + new Vector3(x, 0, -.004f)).ToArray();
                var changed = Fit(fit);
                var actual = SurfaceContact.Find(inner, changed, c, refine, reference);
                var expected = SurfaceContact.Find(inner, changed, c, refine);
                CollectionAssert.AreEqual(expected.Planes, actual.Planes);
                CollectionAssert.AreEquivalent(expected.Depth, actual.Depth);
                var now = cache.Solve(0, 0, false, inner, new List<SurfaceContact> { actual }, c, true);
                var full = new ContactSolver(inner, new[] { expected }, c);
                CollectionAssert.AreEqual(full.Delta, now.Delta);
                Assert.AreEqual(refine ? 0 : 1, cache.Hits);
            }
        }
    }
}
