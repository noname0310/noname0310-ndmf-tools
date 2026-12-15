using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.preview;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private SMR ContactProxy(SMR source)
        {
            var p = Clothing();
            p.sharedMesh = source.sharedMesh;
            p.bones = source.bones;
            p.rootBone = source.rootBone;
            p.localBounds = source.localBounds;
            return p;
        }

        [Test]
        public void ContactRefreshSharesGeometryAcrossProxiesUntilLastOwnerReleasesIt()
        {
            root.AddComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
            var body = Clothing(0);
            var outfit = Clothing(-.002f);
            var profile = Contact(body, outfit);
            var group = RenderGroup.For(new Renderer[] { body, outfit })
                .WithData(new[] { profile }, (a, b) => a.SequenceEqual(b));
            var first = new (Renderer, Renderer)[] { (body, ContactProxy(body)), (outfit, ContactProxy(outfit)) };
            var filter = new ContactPreviewFilter();
            var a = filter.Instantiate(group, first, ComputeContext.NullContext).GetAwaiter().GetResult();
            IRenderFilterNode b = null;
            Mesh result = null;
            try
            {
                a.OnFrame(body, first[0].Item2);
                result = ((SMR)first[0].Item2).sharedMesh;
                Assert.AreNotSame(body.sharedMesh, result);
                var fresh = ContactProxy(body);
                var second = new (Renderer, Renderer)[] { (outfit, ContactProxy(outfit)), (body, fresh) };
                b = a.Refresh(second, new ComputeContext("Contact rebind"), RenderAspects.Everything)
                     .GetAwaiter().GetResult();
                Assert.IsNotNull(b);
                a.Dispose();
                a = null;
                Assert.IsTrue(result != null);
                b.OnFrame(body, fresh);
                Assert.AreSame(result, fresh.sharedMesh);
                second[0].Item2.enabled = false;
                second[1].Item2 = ContactProxy(body);
                Assert.IsNull(b.Refresh(second, new ComputeContext("Contact disabled"), RenderAspects.Shapes)
                               .GetAwaiter().GetResult());
            }
            finally
            {
                a?.Dispose();
                b?.Dispose();
            }
            Assert.IsTrue(result == null);
        }

        [Test]
        public void ContactRefreshChecksPosedInputsEvenOnMaterialNotifications()
        {
            var src = Clothing();
            var mesh = src.sharedMesh;
            mesh.AddBlendShapeFrame("Shape", 100, new[] { Vector3.forward, Vector3.zero, Vector3.zero }, null, null);
            var p = ContactProxy(src);
            var pairs = new Dictionary<SMR, SMR> { { src, p } };
            var snapshot = new ContactPreviewInputs(pairs);
            bool Matches() => snapshot.Matches(pairs, RenderAspects.Material);
            Assert.IsTrue(Matches());
            p.enabled = false;
            Assert.IsFalse(Matches());
            p.enabled = true;
            p.SetBlendShapeWeight(0, 1);
            Assert.IsFalse(Matches());
            p.SetBlendShapeWeight(0, 0);
            Assert.IsTrue(Matches());
            p.bones[0].position = Vector3.right;
            Assert.IsFalse(Matches());
            p.bones[0].position = Vector3.zero;
            Assert.IsTrue(Matches());
            p.localBounds = new Bounds(Vector3.one, Vector3.one);
            Assert.IsFalse(Matches());
            p.localBounds = src.localBounds;
            p.quality = SkinQuality.Bone1;
            Assert.IsFalse(Matches());
            p.quality = src.quality;
            Assert.IsTrue(Matches());
            p.sharedMesh = Body().sharedMesh;
            Assert.IsFalse(Matches());
            var upstream = new ContactPreviewInputs(pairs);
            Assert.IsTrue(upstream.Matches(pairs, RenderAspects.Mesh));
            p.sharedMesh.triangles = new[] { 0, 2, 1 };
            Assert.IsFalse(upstream.Matches(pairs, RenderAspects.Mesh));
            Assert.IsFalse(snapshot.Matches(new Dictionary<SMR, SMR>(), RenderAspects.Everything));
        }

        [Test]
        public void ContactRefreshDistinguishesGeneratedMeshContentsAcrossLifetimes()
        {
            var src = Clothing();
            var p = ContactProxy(src);
            var pairs = new Dictionary<SMR, SMR> { { src, p } };
            var mesh = p.sharedMesh = Object.Instantiate(src.sharedMesh);
            ownedMeshes.Add(mesh);
            var delta = new[] { Vector3.zero, Vector3.up, Vector3.forward };
            mesh.AddBlendShapeFrame("Shape", 100, delta, null, null);
            var snapshot = new ContactPreviewInputs(pairs);
            var output = new SurfaceOutput(src, p);
            output.RetainPreviewSource();
            try
            {
                var next = Object.Instantiate(mesh);
                next.name = mesh.name;
                ownedMeshes.Add(next);
                p.sharedMesh = next;
                Object.DestroyImmediate(mesh);
                Assert.IsTrue(output.PreviewSource != null);
                Assert.IsTrue(snapshot.Matches(pairs, RenderAspects.Everything));
                next.ClearBlendShapes();
                next.AddBlendShapeFrame("Shape", 100, delta, delta, null);
                Assert.IsFalse(snapshot.Matches(pairs, RenderAspects.Mesh));
                next.ClearBlendShapes();
                next.AddBlendShapeFrame("Shape", 100, delta, null, null);
                Assert.IsTrue(snapshot.Matches(pairs, RenderAspects.Mesh));
                next.uv = new[] { Vector2.one, Vector2.zero, Vector2.down };
                Assert.IsFalse(snapshot.Matches(pairs, RenderAspects.Everything));
            }
            finally
            {
                output.Dispose();
            }
            Assert.IsTrue(output.PreviewSource == null);
        }

        [Test]
        public void ContactRefreshRejectsAccumulatedMotionButIgnoresConstraintRoundoff()
        {
            var basis = Matrix4x4.Translate(new Vector3(12.12f, .63f, -.06f));
            var jitter = basis;
            jitter.m11 -= 5.96046448e-8f;
            jitter.m13 += 5.96046448e-8f;
            Assert.IsTrue(ContactPreviewInputs.SamePose(basis, jitter));
            var shifted = basis;
            shifted.m03 += .00001f;
            Assert.IsFalse(ContactPreviewInputs.SamePose(basis, shifted));
            var zero = Matrix4x4.Scale(new Vector3(0, 1, 1));
            var tiny = Matrix4x4.Scale(new Vector3(1e-8f, 1, 1));
            Assert.IsFalse(ContactPreviewInputs.SamePose(zero, tiny));
            Assert.IsFalse(ContactPreviewInputs.SamePose(tiny, zero));
            jitter.m00 = float.NaN;
            Assert.IsFalse(ContactPreviewInputs.SamePose(basis, jitter));

            var src = Clothing();
            var p = ContactProxy(src);
            var pairs = new Dictionary<SMR, SMR> { { src, p } };
            var snapshot = new ContactPreviewInputs(pairs);
            p.rootBone.localPosition = Vector3.up * .0000006f;
            Assert.IsTrue(snapshot.Matches(pairs, RenderAspects.Shapes));
            p.rootBone.localPosition += Vector3.up * .0000006f;
            Assert.IsFalse(snapshot.Matches(pairs, RenderAspects.Shapes));
        }

        [Test]
        public void ContactRefreshMapsNewShadowBonesButRejectsDifferentSkinning()
        {
            var src = Clothing();
            var p = ContactProxy(src);
            var pairs = new Dictionary<SMR, SMR> { { src, p } };
            var snapshot = new ContactPreviewInputs(pairs);
            var shadow = new GameObject("Shadow");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(shadow, scene);
            p.bones = new[] { shadow.transform };
            Assert.IsTrue(snapshot.Matches(pairs, RenderAspects.Everything));
            shadow.transform.position = Vector3.forward * .00001f;
            Assert.IsFalse(snapshot.Matches(pairs, RenderAspects.Everything));
            p.bones = new[] { root.transform };
            Assert.IsFalse(snapshot.Matches(pairs, RenderAspects.Everything));
        }
    }
}
