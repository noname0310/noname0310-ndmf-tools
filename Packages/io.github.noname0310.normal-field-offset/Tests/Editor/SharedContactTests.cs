using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [Test]
        public void SharedBodyRespectDependenciesAndSeparateAxes()
        {
            var body = Body();
            var a = Clothing();
            var b = Clothing();
            var first = Contact(body, a);
            var second = Contact(body, b);
            var lining = Contact(a, Clothing());
            first.AdaptiveTessellation = second.AdaptiveTessellation = true;
            first.AdditionalTriangles = 24;
            second.AdditionalTriangles = 36;
            Assert.AreEqual(36, ContactGroup.Collect(new[] { first, second }).Single().Budget);
            Assert.AreEqual(2, ContactGroup.Collect(new[] { first, lining, second }).Count);
            var reuse = Contact(body, a);
            Assert.AreEqual(3, ContactGroup.Collect(new[] { first, lining, reuse }).Count);
            Assert.AreEqual(2, ContactGroup.Collect(new[] { first, reuse }).Count);
            second.BoneAxisBlend = .2f;
            Assert.AreEqual(2, ContactGroup.Collect(new[] { first, second }).Count);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SharedSurfaceSolvesBothLimitsInEitherOrder(bool reverse)
        {
            var inner = Clothing(0);
            var a = Contact(inner, Clothing(-.001f));
            var b = Contact(inner, Clothing(-.002f));
            a.ClearanceMm = .25f;
            b.ClearanceMm = 1;
            a.VolumeRecovery = .3f;
            b.VolumeRecovery = 1;
            var group = ContactGroup.Collect(reverse ? new[] { b, a } : new[] { a, b }).Single();
            var batch = new ContactBatch(group, root.transform, 0);
            try
            {
                batch.Run();
                Assert.AreEqual(3, batch.Outputs.Count);
                foreach (var v in Bake(inner))
                    Assert.AreEqual(-.003f, v.z, 1e-5f);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void IndependentProfilesBuildJointAndIndividualCorrectives()
        {
            var inner = Clothing(0);
            inner.name = "Inner";
            var a = Clothing(-.001f);
            var b = Clothing(-.002f);
            a.name = "A";
            b.name = "B";
            var first = Contact(inner, a);
            var second = Contact(inner, b);
            second.ClearanceMm = 1;
            var group = ContactGroup.Collect(new[] { first, second }).Single();
            var (services, controller, clip) = VirtualFX();
            clip.SetFloatCurve("A", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 0, 1, 1));
            clip.SetFloatCurve("B", typeof(GameObject), "m_IsActive", AnimationCurve.Linear(0, 1, 1, 0));
            var batch = new ContactBatch(group, root.transform, 0, services);
            try
            {
                batch.Run();
                Assert.AreEqual(2, controller.Parameters.Count);
                Assert.AreEqual(3, batch.Shapes);
                Assert.AreEqual(-.003f, Bake(inner)[0].z, 1e-5);
                inner.SetBlendShapeWeight(2, 0);
                inner.SetBlendShapeWeight(0, 0);
                float one = Bake(inner)[0].z;
                inner.SetBlendShapeWeight(1, 0);
                Assert.AreEqual(0, Bake(inner)[0].z, 1e-5);
                inner.SetBlendShapeWeight(0, 100);
                Assert.AreEqual(-.0045f, one + Bake(inner)[0].z, 1e-5);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void SharedDragSwitchesGarmentsWithoutOverwritingTheBase()
        {
            var inner = Clothing(0);
            var a = Clothing(.0005f);
            var b = Clothing(.0008f);
            var first = Contact(inner, a);
            var second = Contact(inner, b);
            first.PullOuterMeshIn = second.PullOuterMeshIn = true;
            first.CompressionMm = 2;
            second.CompressionMm = 1;
            var group = ContactGroup.Collect(new[] { first, second }).Single();
            using var preview = new ContactDragPreview(group);
            var batch = new ContactBatch(group, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                var one = batch.Outputs.Single(o => o.Original == a);
                var two = batch.Outputs.Single(o => o.Original == b);
                ContactDragPreview.Show(first, new ContactDragPreview.Values(first) { Inner = -3 });
                Assert.NotNull(one.Draft);
                Assert.IsNull(two.Draft);
                ContactDragPreview.Show(second, new ContactDragPreview.Values(second) { Inner = -4 });
                Assert.IsNull(one.Draft);
                Assert.NotNull(two.Draft);
                ContactDragPreview.End(second);
                Assert.IsTrue(batch.Outputs.All(o => o.Draft == null));
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void FixedOuterUsesClearanceWhileZeroOuterStillFitsTheGarment()
        {
            var inner = Clothing(0);
            var outer = Clothing(.005f);
            var c = Contact(inner, outer);
            c.CompressionMm = c.ClearanceMm;
            var original = outer.sharedMesh;
            Solve(c);
            Assert.AreSame(original, outer.sharedMesh);
            c.PullOuterMeshIn = true;
            Solve(c);
            Assert.Less(Bake(outer)[0].z, .005f);
        }

        [Test]
        public void PreviewExtendsOnlyRecognizedTablesAndDoesNotWriteAssets()
        {
            var shader = ShaderUtil.CreateShaderAsset(@"Shader ""Hidden/MFD/Vertex table fixture"" {
                Properties {
                    _Count (""Length"", Float) = 3
                    _Size (""Shape"", Vector) = (2,2,.5,.5)
                    _Stream (""Samples"", 2D) = ""black"" {}
                }
                SubShader { Pass {} }
            }", false);
            var material = new Material(shader);
            var texture = new Texture2D(2, 2, TextureFormat.RGBAFloat, false, true)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            var input = Clothing(0).sharedMesh;
            var output = Object.Instantiate(input);
            ownedMeshes.Add(output);
            try
            {
                output.vertices = input.vertices.Concat(new[] { Vector3.zero, Vector3.up }).ToArray();
                var pixels = input.vertices.Select(p => new Color(p.x, p.y, p.z, 1))
                                     .Concat(new[] { Color.clear }).ToArray();
                texture.SetPixels(pixels);
                texture.Apply();
                material.SetTexture("_Stream", texture);
                Material copy;
                using (var previews = new ContactVertexTextures())
                {
                    copy = previews.Extend(material, input, output);
                    Assert.NotNull(copy);
                    Assert.AreEqual(5, copy.GetFloat("_Count"));
                    Assert.AreEqual(3, copy.GetTexture("_Stream").height);
                    Assert.AreEqual(3, material.GetFloat("_Count"));
                    Assert.AreSame(texture, material.GetTexture("_Stream"));
                    pixels[0].g += .1f;
                    texture.SetPixels(pixels);
                    texture.Apply();
                    Assert.IsNull(previews.Extend(material, input, output));
                    pixels[0].g -= .1f;
                    pixels[3] = Color.white;
                    texture.SetPixels(pixels);
                    texture.Apply();
                    Assert.IsNull(previews.Extend(material, input, output));
                }
                Assert.IsTrue(copy == null);
            }
            finally
            {
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }
    }
}
