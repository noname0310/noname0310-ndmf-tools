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
