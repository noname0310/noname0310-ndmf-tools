using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void PressureWindowsPreserveMaskOrderAndMutableLayerSolutions(bool layered, bool recover)
        {
            var body = Clothing(0);
            var lining = Clothing(.001f);
            var covers = new[] { Clothing(-.001f), Clothing(-.003f), Clothing(-.002f) };
            var c = Contact(body, covers);
            if (layered) Interleave(c, 1, lining);
            c.VolumeRecovery = recover ? .6f : 0;
            c.MaximumBulgeMm = 2;
            var rig = new ContactRig(root.transform, c);
            ContactSurface Input(SMR r, bool inner) =>
                new ContactSurface(new SurfaceGraph(r), r, rig, c, inner, null);
            var bodies = layered ? new[] { Input(body, true), Input(lining, true) } : new[] { Input(body, true) };
            var fits = covers.Select((r, i) => new GarmentFit(Input(r, false), bodies, c, 1 << i)).ToArray();
            var planes = bodies.Select(b => fits.Select(f => SurfaceContact.Find(b, f, c, false)).ToArray()).ToArray();
            Assert.IsTrue(planes[0].All(p => p.Planes.Any(q => q.Limit < 0)));
            var inputs = new ContactSolveInputs(c, bodies, fits, covers.Select(_ => c).ToArray(), planes,
                layered ? new[] { 0, 1 } : null, layered ? new[] { 0, 8 } : null);
            int[] masks = Enumerable.Range(0, layered ? 16 : 8).ToArray();
            var pressure = new ContactPressureCache();
            var cache = new ContactSolveCache(1024 * 1024);
            // Warm alternating masks only, leaving gaps in the work queue.
            var warm = new ContactMaskSolver(inputs, 0, false, true, null, cache);
            foreach (int mask in masks.Where(m => m % 4 == 2))
            {
                warm.Schedule(mask);
                warm.Solve(mask, default).GetAwaiter().GetResult();
            }
            foreach (bool rest in new[] { true, false })
            {
                var serial = new ContactMaskSolver(inputs, 0, rest, true, null, null);
                var batched = new ContactMaskSolver(inputs, 0, rest, true, pressure, rest ? cache : null);
                foreach (int mask in masks)
                {
                    serial.Schedule(mask);
                    batched.Schedule(mask);
                }
                Assert.AreEqual(rest ? masks.Length / 4 : 0, batched.Hits);
                for (int k = 0; k < masks.Length; k++)
                {
                    var expected = serial.Solve(masks[k], default).GetAwaiter().GetResult();
                    batched.PrepareWindow(masks, k);
                    var actual = batched.Solve(masks[k], default).GetAwaiter().GetResult();
                    Assert.AreEqual(expected.GapError, actual.GapError);
                    CollectionAssert.AreEqual(expected.Releases, actual.Releases);
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        Assert.AreEqual(expected.Bodies[i].MaxError, actual.Bodies[i].MaxError);
                        Assert.AreEqual(expected.Bodies[i].UnavoidableError, actual.Bodies[i].UnavoidableError);
                        Assert.AreEqual(expected.Bodies[i].Delta, actual.Bodies[i].Delta);
                    }
                }
            }
            Assert.Greater(pressure.Hits, 0);
        }

        [Test]
        public void ShadingSnapshotSharesOnlyTheAuthoredPoseAcrossMasks()
        {
            var renderer = Clothing(0);
            var mesh = renderer.sharedMesh;
            mesh.tangents = Enumerable.Repeat(new Vector4(1, 0, 0, -1), 3).ToArray();
            mesh.AddBlendShapeFrame("BodyShape", 100, new[] { Vector3.forward * .045f, Vector3.zero, Vector3.zero },
                new[] { Vector3.right * .3f, Vector3.zero, Vector3.zero }, null);
            renderer.SetBlendShapeWeight(0, 75);
            var output = new SurfaceOutput(renderer, renderer);
            try
            {
                var pose = new SurfaceOutput.ShadingPose();
                var left = new[] { Vector3.up * .015f, Vector3.zero, Vector3.forward * .02f };
                var right = new[] { Vector3.zero, Vector3.back * .03f, Vector3.zero };
                var first = output.PrepareFrame(left, true, sample: pose);
                var points = pose.Points;
                var shared = output.PrepareFrame(right, true, sample: pose);
                var independent = output.PrepareFrame(right, true);
                Assert.AreSame(points, pose.Points);
                Assert.AreNotEqual(first.Positions, shared.Positions);
                CollectionAssert.AreEqual(independent.Positions, shared.Positions);
                CollectionAssert.AreEqual(independent.Normals, shared.Normals);
                CollectionAssert.AreEqual(independent.Tangents, shared.Tangents);
                renderer.SetBlendShapeWeight(0, 0);
                var rest = output.PrepareFrame(right, true, sample: new SurfaceOutput.ShadingPose());
                Assert.IsFalse(shared.Normals.SequenceEqual(rest.Normals));
            }
            finally { output.Dispose(); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GarmentFitSharesOnlyIdenticalProjectedInputs(bool layered)
        {
            var body = Clothing(0);
            var cloth = Clothing(.005f);
            var c = Contact(body, cloth);
            var lining = layered ? Clothing(.001f) : null;
            if (layered) Interleave(c, 1, lining);
            c.PullOuterMeshIn = true;
            c.CaptureMm = 15;
            c.CompressionMm = 2;
            c.EdgePressure = false;
            var rig = new ContactRig(root.transform, c);
            var template = new ContactSurface(new SurfaceGraph(cloth), cloth, rig, c, false, null);
            var reference = new GarmentFit.Reference(template, c);
            var skin = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
            var supports = layered
                ? new[] { skin, new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null) }
                : new[] { skin };

            GarmentFit Fit(bool reuse) =>
                new GarmentFit(template.ForFit(), supports, c, 0, null, null, null, null, reuse ? reference : null);

            var baseline = Fit(true);
            Assert.IsTrue(baseline.Delta.Any(d => d.sqrMagnitude > 0));
            var replay = new GarmentFit(template.ForFit(), supports, c, 0, baseline.Field, null, null, null, reference);
            Assert.IsFalse(baseline.Reused);
            Assert.IsTrue(replay.Reused);
            Assert.AreSame(baseline.Delta, replay.Delta);
            Assert.AreSame(baseline.Fitted, replay.Fitted);
            Assert.AreSame(baseline.Field, replay.Field);
            var other = new ContactSurface(template.G, cloth, rig, c, false, null);
            Assert.IsFalse(reference.Owns(other, c));
            // Changing only the lower support can alter a fitted layer's target
            // even though the nearest hit on the lining did not move.
            var softness = (float[])skin.Softness.Clone();
            System.Array.Clear(skin.Softness, 0, skin.Softness.Length);
            var actual = Fit(true);
            var expected = Fit(false);
            CollectionAssert.AreEqual(expected.Delta, actual.Delta);
            CollectionAssert.AreNotEqual(baseline.Delta, expected.Delta);
            softness.CopyTo(skin.Softness, 0);
            Assert.AreSame(baseline.Delta, Fit(true).Delta);
            var copy = template.ForFit();
            copy.Edge[0] = 1;
            copy.Direction[0] = Vector3.zero;
            Assert.AreNotEqual(template.Edge[0], copy.Edge[0]);
            Assert.AreNotEqual(template.Direction[0], copy.Direction[0]);
        }

        [TestCase(false, false, false, 2)]
        [TestCase(true, false, false, 3)]
        [TestCase(false, true, false, 3)]
        [TestCase(false, false, true, 3)]
        public void PairedClothingSwitchesNeedProofBeforeDroppingTheirJointTerm(
            bool fade, bool startBoth, bool partial, int expected)
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            b.gameObject.SetActive(startBoth);
            var c = Contact(body, a, b);
            var (services, controller, clip) = VirtualFX();
            controller.SetParameter("Swap", new AnimatorControllerParameter {
                name = "Swap", type = AnimatorControllerParameterType.Bool
            });
            void Layer(string path, bool initial)
            {
                clip.SetFloatCurve(path, typeof(GameObject), "m_IsActive", AnimationCurve.Constant(0, 1, 1));
                var layer = controller.AddLayer(LayerPriority.Default, "Switch " + path);
                layer.DefaultWeight = partial ? .5f : 1;
                var sm = layer.StateMachine;
                VirtualState State(bool show)
                {
                    var effect = VirtualClip.Create(path + show);
                    effect.SetFloatCurve(path, typeof(GameObject), "m_IsActive",
                                         AnimationCurve.Constant(0, 1, show ? 1 : 0));
                    var state = sm.AddState(show ? "On" : "Off", effect);
                    state.WriteDefaultValues = true;
                    return state;
                }
                var first = sm.DefaultState = State(initial);
                var second = State(!initial);
                var yes = new AnimatorCondition { parameter = "Swap", mode = AnimatorConditionMode.If };
                var no = new AnimatorCondition { parameter = "Swap", mode = AnimatorConditionMode.IfNot };
                var entry = VirtualTransition.Create();
                entry.SetDestination(second);
                entry.Conditions = ImmutableList.Create(yes);
                sm.EntryTransitions = ImmutableList.Create(entry);
                VirtualStateTransition Exit(AnimatorCondition when)
                {
                    var t = VirtualStateTransition.Create();
                    t.SetExitDestination();
                    t.ExitTime = null;
                    t.Duration = fade ? .2f : 0;
                    t.Conditions = ImmutableList.Create(when);
                    return t;
                }
                first.Transitions = ImmutableList.Create(Exit(yes));
                second.Transitions = ImmutableList.Create(Exit(no));
            }
            Layer("A", true);
            Layer("B", false);
            Assert.AreEqual(expected, Solve(c, services).Shapes);
        }

        [Test]
        public void DisconnectedStatesDoNotDriveContact()
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "Outer";
            var c = Contact(body, a);
            var (services, controller, _) = VirtualFX();
            var clip = VirtualClip.Create("Unconnected");
            clip.SetFloatCurve("Outer", typeof(GameObject), "m_IsActive", AnimationCurve.Constant(0, 1, 0));
            controller.Layers.First().StateMachine.AddState("Unconnected", clip);
            Assert.AreEqual(0, Solve(c, services).Shapes);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SwitchedShapeOnlySolvesMasksWithTheAffectedSurface(bool layered)
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "A";
            var b = Clothing(-.002f);
            b.name = "B";
            var c = Contact(body, a, b);
            if (layered)
            {
                var lining = Clothing(.0001f);
                lining.name = "Lining";
                Interleave(c, .5f, lining);
            }
            a.sharedMesh.AddBlendShapeFrame("Pressure", 100,
                Enumerable.Repeat(Vector3.back * .003f, 3).ToArray(), null, null);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("A", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 0, 1, 1));
            clip.SetFloatCurve("B", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
            clip.SetFloatCurve("A", typeof(SMR), "blendShape.Pressure", AnimationCurve.Linear(0, 0, 1, 100));
            var batch = Solve(c, services);
            Assert.GreaterOrEqual(batch.ReusedSolves, 1);
            var names = Enumerable.Range(0, body.sharedMesh.blendShapeCount)
                                  .Select(body.sharedMesh.GetBlendShapeName).ToArray();
            CollectionAssert.Contains(names, "__MFD_0_1_1");
            CollectionAssert.Contains(names, "__MFD_0_3_1");
            CollectionAssert.DoesNotContain(names, "__MFD_0_2_1");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReturningFrameDoesNotRemoveAnIntermediateContactSample(bool normalOnlyEndpoint)
        {
            var body = Clothing(0);
            body.name = "Inner";
            var a = Clothing(-.001f);
            a.name = "A";
            var c = Contact(body, a);
            c.ShapeSamples = 2;
            var zero = new Vector3[3];
            var motion = Enumerable.Repeat(Vector3.back * .003f, 3).ToArray();
            a.sharedMesh.AddBlendShapeFrame("Pulse", 50, motion, zero, zero);
            a.sharedMesh.AddBlendShapeFrame("Pulse", 100, zero, normalOnlyEndpoint ? motion : zero, zero);
            var (services, _, clip) = VirtualFX();
            clip.SetFloatCurve("A", typeof(SMR), "blendShape.Pulse", AnimationCurve.Linear(0, 0, 1, 100));
            var motionPlan = new ContactAnimation(c, root.transform, new[] { body }, new[] { a }, services);
            Assert.AreEqual(normalOnlyEndpoint ? 3 : 2, motionPlan.Poses.Count);
            Assert.AreEqual(50, motionPlan.Poses[1].Value);
            Assert.AreEqual(100, motionPlan.Poses[1].High);
        }

        [Test]
        public void DisjointSwitchesDoNotConnectThroughAnAbsentBridge()
        {
            var map = new ContactFootprints();
            map.Add(1, new Bounds(Vector3.zero, Vector3.one));
            map.Add(2, new Bounds(Vector3.right * 3, Vector3.one));
            map.Add(4, new Bounds(Vector3.right * 1.5f, Vector3.one * 3));
            var edges = new int[3];
            map.Connect(new[] { 1, 2, 4 }, edges);
            CollectionAssert.AreEqual(new[] { 4, 4, 3 }, edges);
        }

        [TestCase(false, 0)]
        [TestCase(true, 2)]
        public void DisjointLayersOnlyShareTermsThroughPresentBridges(bool bridge, int expected)
        {
            var map = new ContactFootprints();
            map.Add(1, new Bounds(Vector3.zero, Vector3.one));
            map.Add(2, new Bounds(Vector3.right * 3, Vector3.one));
            if (bridge)
            {
                map.Add(0, new Bounds(Vector3.right, Vector3.one * 1.2f));
                map.Add(0, new Bounds(Vector3.right * 2, Vector3.one * 1.2f));
            }
            var edges = new int[2];
            map.Connect(new[] { 1, 2 }, edges);
            Assert.AreEqual(expected, edges[0]);
            Assert.AreEqual(bridge ? 1 : 0, edges[1]);
        }

        [Test]
        public void CumulativeBudgetIsPerVertexAndRejectedTermsDoNotSpendIt()
        {
            var budget = new ContactCorrectionBudget();
            var p = new[] { Vector3.right * .00003f, Vector3.zero };
            var blank = new Vector3[2];
            Assert.IsFalse(budget.TryOmit(p, blank, blank, 0));
            Assert.IsTrue(budget.TryOmit(p, blank, blank, .05f));
            Assert.IsFalse(budget.TryOmit(p, blank, blank, .05f));
            var q = new[] { Vector3.zero, p[0] };
            var crease = new[] { Vector3.zero, Vector3.up * .02f };
            Assert.IsFalse(budget.TryOmit(q, crease, blank, .05f));
            Assert.IsFalse(budget.TryOmit(q, blank, crease, .05f));
            Assert.IsTrue(budget.TryOmit(q, blank, blank, .05f));
            Assert.AreEqual(2, budget.Omitted);
            Assert.AreEqual(.03f, budget.MaxSpentMm, .00001f);
        }
    }
}
