using System.Collections;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private static NormalFieldOffset Offset(SMR clothing, SMR body, float amount = .002f)
        {
            var c = clothing.gameObject.AddComponent<NormalFieldOffset>();
            c.TargetBody = body;
            c.Offset = amount;
            return c;
        }

        private static RenderGroup OffsetGroup(params NormalFieldOffset[] settings) =>
            RenderGroup.For(settings.SelectMany(c => new Renderer[] { c.GetComponent<SMR>(), c.TargetBody }).Distinct())
                       .WithData(settings, (a, b) => a.SequenceEqual(b));

        private static (Renderer, Renderer)[] Pairs(params SMR[] proxies) =>
            Enumerable.Range(0, proxies.Length / 2).Select(i => ((Renderer)proxies[2 * i], (Renderer)proxies[2 * i + 1])).ToArray();

        private static IRenderFilterNode Rebind(IRenderFilterNode node, params SMR[] proxies) =>
            node.Refresh(Pairs(proxies), ComputeContext.NullContext, RenderAspects.Everything).GetAwaiter().GetResult();

        [Test]
        public void OffsetRefreshReusesSiblingsAndRetainsMeshesUntilTheirLastGeneration()
        {
            var body = Body();
            var a = Clothing();
            var b = Clothing();
            var setting = Offset(a, body);
            var group = OffsetGroup(setting, Offset(b, body));
            var firstA = ContactProxy(a);
            var firstB = ContactProxy(b);
            var node = new NormalFieldOffsetPreview().Instantiate(group,
                Pairs(body, ContactProxy(body), a, firstA, b, firstB), ComputeContext.NullContext).GetAwaiter().GetResult();
            IRenderFilterNode next = null;
            Mesh a0 = firstA.sharedMesh, b0 = firstB.sharedMesh, a1 = null;
            try
            {
                Assert.AreNotSame(a.sharedMesh, a0);
                Assert.AreNotSame(b.sharedMesh, b0);
                setting.Offset = -.004f;
                var secondA = ContactProxy(a);
                var secondB = ContactProxy(b);
                next = Rebind(node, b, secondB, body, ContactProxy(body), a, secondA);
                Assert.AreEqual(RenderAspects.Mesh, next.WhatChanged);
                a1 = secondA.sharedMesh;
                Assert.AreNotSame(a0, a1);
                Assert.AreSame(b0, secondB.sharedMesh);
                CollectionAssert.AreEqual(Generate(a, body, setting.Offset).Mesh.vertices, a1.vertices);
                Assert.AreSame(a0, firstA.sharedMesh);
                node.Dispose();
                node = null;
                Assert.IsTrue(a0 == null);
                Assert.IsTrue(b0 != null);
                var fresh = ContactProxy(b);
                next.OnFrame(b, fresh);
                Assert.AreSame(b0, fresh.sharedMesh);
                Assert.AreEqual(Generate(b, body, .002f).LocalBounds, fresh.localBounds);
            }
            finally
            {
                node?.Dispose();
                next?.Dispose();
            }
            Assert.IsTrue(a1 == null && b0 == null);
        }

        [Test]
        public void OffsetRefreshResamplesOnlyDependentsOfAnEditedHiddenField()
        {
            var body = Body();
            var other = Body();
            var a = Clothing();
            var b = Clothing();
            var c = Clothing();
            var group = OffsetGroup(Offset(a, body), Offset(b, body), Offset(c, other));
            var pa = ContactProxy(a);
            var pb = ContactProxy(b);
            var pc = ContactProxy(c);
            var target = ContactProxy(body);
            target.enabled = false;
            using var first = new NormalFieldOffsetPreview().Instantiate(group,
                Pairs(body, target, other, ContactProxy(other), a, pa, b, pb, c, pc),
                ComputeContext.NullContext).GetAwaiter().GetResult();
            var angle = ContactProxy(body);
            angle.enabled = false;
            angle.sharedMesh = Object.Instantiate(body.sharedMesh);
            ownedMeshes.Add(angle.sharedMesh);
            angle.sharedMesh.normals = Enumerable.Repeat(Vector3.right, 3).ToArray();
            var nextA = ContactProxy(a);
            var nextB = ContactProxy(b);
            var nextC = ContactProxy(c);
            using var next = Rebind(first, body, angle, other, ContactProxy(other), a, nextA, b, nextB, c, nextC);
            Assert.AreNotSame(pa.sharedMesh, nextA.sharedMesh);
            Assert.AreNotSame(pb.sharedMesh, nextB.sharedMesh);
            Assert.AreSame(pc.sharedMesh, nextC.sharedMesh);
            AssertVector(Vector3.right * .002f, nextA.sharedMesh.vertices[0] - a.sharedMesh.vertices[0]);
            AssertVector(Vector3.forward * .002f, pa.sharedMesh.vertices[0] - a.sharedMesh.vertices[0]);
        }

        [Test]
        public void OffsetRefreshAccumulatesSmallMotionAndChecksShapesOnMaterialChanges()
        {
            var body = Body();
            var a = Clothing();
            var delta = Enumerable.Repeat(Vector3.forward * .05f, 3).ToArray();
            a.sharedMesh.AddBlendShapeFrame("Move", 100, delta, null, null);
            var setting = Offset(a, body);
            setting.MaxDistance = .02f;
            var first = ContactProxy(a);
            using var node = new NormalFieldOffsetPreview().Instantiate(OffsetGroup(setting),
                Pairs(body, ContactProxy(body), a, first), ComputeContext.NullContext).GetAwaiter().GetResult();
            a.bones[0].position = Vector3.right * .0000006f;
            var tiny = ContactProxy(a);
            using var stable = Rebind(node, body, ContactProxy(body), a, tiny);
            Assert.AreSame(first.sharedMesh, tiny.sharedMesh);
            Assert.AreEqual((RenderAspects)0, stable.WhatChanged);
            a.bones[0].position += Vector3.right * .0000006f;
            var shifted = ContactProxy(a);
            using var moved = Rebind(stable, body, ContactProxy(body), a, shifted);
            Assert.AreNotSame(tiny.sharedMesh, shifted.sharedMesh);
            var changed = ContactProxy(a);
            changed.SetBlendShapeWeight(0, 100);
            using var shaped = moved.Refresh(Pairs(body, ContactProxy(body), a, changed), ComputeContext.NullContext,
                                            RenderAspects.Material).GetAwaiter().GetResult();
            Assert.AreNotSame(shifted.sharedMesh, changed.sharedMesh);
            CollectionAssert.AreEqual(a.sharedMesh.vertices, changed.sharedMesh.vertices);
        }

        [Test]
        public void OffsetRefreshRestoresZeroAndRechecksTheDistanceLimit()
        {
            var body = Body();
            var a = Clothing();
            var setting = Offset(a, body);
            setting.MaxDistance = .001f;
            var proxy = ContactProxy(a);
            using var first = new NormalFieldOffsetPreview().Instantiate(OffsetGroup(setting),
                Pairs(body, ContactProxy(body), a, proxy), ComputeContext.NullContext).GetAwaiter().GetResult();
            CollectionAssert.AreEqual(a.sharedMesh.vertices, proxy.sharedMesh.vertices);
            setting.MaxDistance = 0;
            var active = ContactProxy(a);
            using var second = Rebind(first, body, ContactProxy(body), a, active);
            AssertVector(Vector3.forward * .002f, active.sharedMesh.vertices[0] - a.sharedMesh.vertices[0]);
            setting.Offset = 0;
            var neutral = ContactProxy(a);
            using var off = Rebind(second, body, ContactProxy(body), a, neutral);
            Assert.AreEqual(RenderAspects.Mesh, off.WhatChanged);
            Assert.AreSame(a.sharedMesh, neutral.sharedMesh);
            setting.Offset = -.004f;
            var restored = ContactProxy(a);
            using var on = Rebind(off, body, ContactProxy(body), a, restored);
            AssertVector(Vector3.back * .004f, restored.sharedMesh.vertices[0] - a.sharedMesh.vertices[0]);
        }

        [Test]
        public void OffsetRefreshUsesOriginalFieldsWhenTargetsAreAlsoGarments()
        {
            var body = Body();
            var a = Clothing();
            var b = Clothing(-.011f);
            var outer = Offset(b, a);
            outer.MaxDistance = .002f;
            var inner = Offset(a, body, .01f);
            var pa = ContactProxy(a);
            var pb = ContactProxy(b);
            using var node = new NormalFieldOffsetPreview().Instantiate(OffsetGroup(inner, outer),
                Pairs(body, ContactProxy(body), a, pa, b, pb), ComputeContext.NullContext).GetAwaiter().GetResult();
            AssertVector(Vector3.forward * .002f, pb.sharedMesh.vertices[0] - b.sharedMesh.vertices[0]);
            inner.Offset = .02f;
            var changed = ContactProxy(a);
            var still = ContactProxy(b);
            using var newer = Rebind(node, body, ContactProxy(body), a, changed, b, still);
            Assert.AreSame(pb.sharedMesh, still.sharedMesh);
            Assert.AreNotSame(pa.sharedMesh, changed.sharedMesh);
        }

        [Test]
        public void FailedOffsetRefreshNeitherPublishesPartialResultsNorDestroysPreviousMeshes()
        {
            var body = Body();
            var a = Clothing();
            var b = Clothing();
            var edit = Offset(a, body);
            var group = OffsetGroup(edit, Offset(b, body));
            var pa = ContactProxy(a);
            var pb = ContactProxy(b);
            using var node = new NormalFieldOffsetPreview().Instantiate(group,
                Pairs(body, ContactProxy(body), a, pa, b, pb), ComputeContext.NullContext).GetAwaiter().GetResult();
            var originalA = pa.sharedMesh;
            edit.Offset = -.001f;
            var ca = ContactProxy(a);
            var cb = ContactProxy(b);
            cb.bones[0].localScale = new Vector3(1, 1, 0);
            Assert.Throws<System.InvalidOperationException>(() => Rebind(node, body, ContactProxy(body), a, ca, b, cb));
            Assert.AreSame(a.sharedMesh, ca.sharedMesh);
            Assert.AreSame(b.sharedMesh, cb.sharedMesh);
            Assert.IsTrue(originalA != null && pb.sharedMesh != null);
        }

        [Test]
        public void OffsetRefreshReusesSearchButReappliesEdgeMaskAndProfile()
        {
            var body = Body();
            var garment = Clothing(.003f);
            var setting = Offset(garment, body, 0);
            setting.MaxDistance = .01f;
            setting.OffsetEdges = true;
            setting.ExtraEdgeOffset = -.001f;
            setting.CustomDistanceFalloff = true;
            setting.DistanceProfile = AnimationCurve.Constant(0, 1, .5f);
            setting.LimitToBones.Add(new BoneInfluence { Bone = garment.rootBone });
            var center = new GameObject("Center").transform;
            center.SetParent(root.transform, false);
            center.position = garment.sharedMesh.vertices[0];
            setting.Masks.Add(new ContactRegion
            {
                Control = ContactControl.Pin, Center = center, Size = Vector3.one * .01f
            });
            var proxy = ContactProxy(garment);
            using var first = new NormalFieldOffsetPreview().Instantiate(OffsetGroup(setting),
                Pairs(body, ContactProxy(body), garment, proxy), ComputeContext.NullContext).GetAwaiter().GetResult();
            setting.ExtraEdgeOffset = -.002f;
            var fresh = ContactProxy(garment);
            using var second = Rebind(first, body, ContactProxy(body), garment, fresh);
            Assert.AreEqual(.003f, fresh.sharedMesh.vertices[0].z, 1e-6f);
            Assert.AreEqual(.002f, fresh.sharedMesh.vertices[1].z, 1e-6f);
            Assert.AreEqual(.0025f, proxy.sharedMesh.vertices[1].z, 1e-6f);
        }

        [Test]
        public void OffsetRefreshDoesNotReuseAnUpstreamMeshWithEditedAttributes()
        {
            var body = Body();
            var garment = Clothing();
            var proxy = ContactProxy(garment);
            var input = Object.Instantiate(garment.sharedMesh);
            ownedMeshes.Add(input);
            proxy.sharedMesh = input;
            using var first = new NormalFieldOffsetPreview().Instantiate(OffsetGroup(Offset(garment, body)),
                Pairs(body, ContactProxy(body), garment, proxy), ComputeContext.NullContext).GetAwaiter().GetResult();
            var fresh = ContactProxy(garment);
            input.uv = new[] { Vector2.right, Vector2.down, Vector2.left };
            fresh.sharedMesh = input;
            using var next = Rebind(first, body, ContactProxy(body), garment, fresh);
            Assert.AreNotSame(proxy.sharedMesh, fresh.sharedMesh);
            CollectionAssert.AreEqual(input.uv, fresh.sharedMesh.uv);
        }

        [UnityTest]
        public IEnumerator OffsetPreviewCancellationDoesNotPublishOrBlockTheNextEditorTask()
        {
            var body = Body();
            var a = Clothing();
            var b = Clothing();
            var group = OffsetGroup(Offset(a, body), Offset(b, body));
            var filter = new NormalFieldOffsetPreview();
            var first = ContactProxy(a);
            var next = ContactProxy(a);
            var firstPairs = Pairs(body, ContactProxy(body), a, first, b, ContactProxy(b));
            var nextPairs = Pairs(body, ContactProxy(body), a, next, b, ContactProxy(b));
            yield return null;
            var canceled = new ComputeContext("Invalidate offset preview");
            var valid = new ComputeContext("Complete offset preview");
            // Hold the scheduler while queuing this generation. Even on a
            // fast CPU the cancellation must precede the first field build.
            var gate = PreviewWork.Schedule(async () => await PreviewWork.Enter(new ComputeContext("Gate")));
            while (!gate.IsCompleted)
                yield return null;
            Task<IRenderFilterNode> task;
            Task<IRenderFilterNode> after;
            using (gate.GetAwaiter().GetResult())
            {
                task = filter.Instantiate(group, firstPairs, canceled);
                Assert.IsFalse(task.IsCompleted);
                canceled.Invalidate();
                after = filter.Instantiate(group, nextPairs, valid);
            }
            var all = Task.WhenAll(task, after);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            while (!all.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(all.IsCompleted);
            using var firstNode = task.GetAwaiter().GetResult();
            using var secondNode = after.GetAwaiter().GetResult();
            Assert.AreSame(a.sharedMesh, first.sharedMesh);
            Assert.IsFalse(valid.IsInvalidated);
            Assert.AreNotSame(a.sharedMesh, next.sharedMesh);
            CollectionAssert.AreEqual(Generate(a, body, .002f).Mesh.vertices, next.sharedMesh.vertices);
        }
    }
}
