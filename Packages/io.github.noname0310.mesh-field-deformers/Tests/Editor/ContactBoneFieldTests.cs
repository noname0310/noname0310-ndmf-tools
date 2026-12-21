using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
#if MFD_MA
using nadena.dev.modular_avatar.core;
#endif

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        // Two nearby surfaces are both inside the pressure prism. Only the
        // near one supports the garment. Both are part of one skinned mesh.
        private (ContactDeformation, Transform, Transform) ForkContact(float mix = .02f)
        {
            var layer = new[] { new Vector3(-.01f, -.01f, 0), new Vector3(.01f, -.01f, 0),
                                new Vector3(0, .01f, 0) };
            var body = Renderer("Panel", layer.Concat(layer.Select(v => v + .006f * Vector3.forward)).ToArray());
            var garment = Renderer("Band", layer.Select(v => .8f * v - .001f * Vector3.forward).ToArray());
            var joint = new GameObject("Fork").transform;
            joint.SetParent(root.transform, false);
            var a = body.bones[0];
            var b = garment.bones[0];
            a.SetParent(joint, false);
            b.SetParent(joint, false);
            body.bones = new[] { a, b };
            body.sharedMesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            body.sharedMesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            body.sharedMesh.boneWeights = Enumerable.Range(0, 6).Select(i => new BoneWeight
            {
                boneIndex0 = i < 3 ? 0 : 1, weight0 = 1 - mix,
                boneIndex1 = i < 3 ? 1 : 0, weight1 = mix
            }).ToArray();
            garment.bones = new[] { a };
            var c = Contact(body, garment);
            c.AdaptSkinWeights = false;
            c.ClearanceMm = .5f;
            return (c, a, b);
        }

        private SurfaceContact ProjectFork(ContactDeformation c, bool refine = false)
        {
            var rig = new ContactRig(root.transform, c);
            var inner = c.InnerMeshes.Single();
            var outer = c.OuterMeshes.Single();
            var body = new ContactSurface(new SurfaceGraph(inner), inner, rig, c, true, null);
            var cloth = new ContactSurface(new SurfaceGraph(outer), outer, rig, c, false, null);
            return SurfaceContact.Find(body, new GarmentFit(cloth, new[] { body }, c, 0), c, refine);
        }

        [Test]
        public void BoneFilterOnlyRemovesUnsupportedProjectionAndItsRefinement()
        {
            var (c, _, _) = ForkContact();
            Assert.IsTrue(c.FilterContactByBoneWeights);
            var filtered = ProjectFork(c).Planes;
            Assert.IsNotEmpty(filtered);
            Assert.IsTrue(filtered.All(p => p.A == 0));
            CollectionAssert.AreEquivalent(new[] { 0 }, ProjectFork(c, true).Depth.Keys);
            c.FilterContactByBoneWeights = false;
            var full = ProjectFork(c).Planes;
            Assert.IsTrue(full.Any(p => p.A == 3));
            CollectionAssert.AreEqual(full.Where(p => p.A == 0), filtered);
            CollectionAssert.AreEquivalent(new[] { 0, 1 }, ProjectFork(c, true).Depth.Keys);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BoneFilterUsesTheSameForkForReceivingAndPressingLayers(bool pressing)
        {
            var (c, _, _) = ForkContact();
            var receiver = c.InnerMeshes.Single();
            var garment = c.OuterMeshes.Single();
            var layer = new ContactLayer { ApplyPressure = pressing, GapMm = c.ClearanceMm };
            c.AdditionalLayers.Add(layer);
            if (pressing)
            {
                c.OuterMeshes.Clear();
                layer.Meshes.Add(garment);
            }
            else
            {
                // A passive lining receives pressure, but generates none of its own.
                receiver = Object.Instantiate(receiver, root.transform);
                layer.Meshes.Add(receiver);
                Assert.AreEqual(0, c.GetPressureWeight(receiver));
            }

            SurfaceContact Project()
            {
                var rig = new ContactRig(root.transform, c);
                var inner = new ContactSurface(new SurfaceGraph(receiver), receiver, rig, c, true, null);
                var upper = new ContactSurface(new SurfaceGraph(garment), garment, rig, c, false, null);
                return SurfaceContact.Find(inner, new GarmentFit(upper, new[] { inner }, c, 0), c, false);
            }

            var filtered = Project().Planes;
            Assert.IsNotEmpty(filtered);
            Assert.IsTrue(filtered.All(p => p.A == 0));
            c.FilterContactByBoneWeights = false;
            var full = Project().Planes;
            Assert.IsTrue(full.Any(p => p.A == 3));
            CollectionAssert.AreEqual(full.Where(p => p.A == 0), filtered);
        }

        [Test]
        public void BoneFilterKeepsBlendedJointsAndUnknownCorrespondence()
        {
            var (c, a, _) = ForkContact(.35f);
            Assert.IsTrue(ProjectFork(c).Planes.Any(p => p.A == 3));
            // Even an exact name match on a separate, unmapped rig is unknown.
            var (strong, _, _) = ForkContact();
            var other = new GameObject(a.name).transform;
            other.SetParent(root.transform, false);
            strong.OuterMeshes[0].bones = new[] { other };
            Assert.IsTrue(ProjectFork(strong).Planes.Any(p => p.A == 3));
        }

        [Test]
        public void BoneFilterRequiresNearestSupportAndHonoursRetainedChildBones()
        {
            var (c, a, b) = ForkContact();
            c.OuterMeshes[0].bones = new[] { b };
            Assert.IsTrue(ProjectFork(c).Planes.Any(p => p.A == 3));
            var retained = new GameObject("Retained").transform;
            retained.SetParent(a, false);
            c.OuterMeshes[0].bones = new[] { retained };
            Assert.IsFalse(ProjectFork(c).Planes.Any(p => p.A == 3));
            b.SetParent(a, false);
            Assert.IsTrue(ProjectFork(c).Planes.Any(p => p.A == 3));
        }

        [Test]
        public void BoneFilterTestsSupportIndependentlyAndKeepsIntersectingTriangles()
        {
            var (c, _, _) = ForkContact(.13f);
            Assert.IsFalse(ProjectFork(c).Planes.Any(p => p.A == 3));
            var mesh = c.OuterMeshes[0].sharedMesh;
            var v = mesh.vertices;
            v[2].z = .007f;
            mesh.vertices = v;
            Assert.IsTrue(ProjectFork(c).Planes.Any(p => p.A == 3 && p.Limit < 0));
        }

        [Test]
        public void BoneFilterInvalidatesProjectionWhenOnlySupportedBranchChanges()
        {
            var (c, _, _) = ForkContact();
            var rig = new ContactRig(root.transform, c);
            var inner = c.InnerMeshes[0];
            var outer = c.OuterMeshes[0];
            var body = new ContactSurface(new SurfaceGraph(inner), inner, rig, c, true, null);
            var cloth = new ContactSurface(new SurfaceGraph(outer), outer, rig, c, false, null);
            var initial = new GarmentFit(cloth, new[] { body }, c, 0);
            var cache = new ContactProjection(body, initial, c, false);
            Assert.IsFalse(SurfaceContact.Find(body, initial, c, false, cache).Planes.Any(p => p.A == 3));
            var next = new GarmentFit(cloth.ForFit(), new[] { body }, c, 0, initial.Field);
            System.Array.Clear(next.Branches, 0, next.Branches.Length);
            var fresh = SurfaceContact.Find(body, next, c, false);
            Assert.IsTrue(fresh.Planes.Any(p => p.A == 3));
            CollectionAssert.AreEqual(fresh.Planes, SurfaceContact.Find(body, next, c, false, cache).Planes);
        }

        [Test]
        public void BoneFilterDoesNotChangeGeometricIntersectionChecks()
        {
            var (c, _, _) = ForkContact();
            var rig = new ContactRig(root.transform, c);
            var inner = c.InnerMeshes[0];
            var outer = c.OuterMeshes[0];
            var body = new ContactSurface(new SurfaceGraph(inner), inner, rig, c, true, null);
            var cloth = new ContactSurface(new SurfaceGraph(outer), outer, rig, c, false, null);
            var crossings = SurfaceContact.InitialCrossings(body, cloth, .0005f, .012f);
            Assert.IsTrue(crossings.Any(x => x.Lower.A == 3));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MultiBranchFitRejectsPressureThroughAnExitAndInvalidatesMovedOccluders(bool refine)
        {
            var tri = new[] { new Vector3(-.01f, -.01f, 0), new Vector3(.01f, -.01f, 0), new Vector3(0, .01f, 0) };
            Vector3[] At(float x, float z) => tri.Select(v => v + new Vector3(x, 0, z)).ToArray();
            var inner = Renderer("Skin", tri.Concat(At(0, .006f)).Concat(At(0, .003f)).Concat(At(.04f, 0)).ToArray());
            var outer = Renderer("Fabric", At(0, -.001f).Concat(At(.04f, -.001f)).ToArray());
            var joint = new GameObject("Joint").transform;
            joint.SetParent(root.transform, false);
            var a = inner.bones[0];
            var b = outer.bones[0];
            a.SetParent(joint, false);
            b.SetParent(joint, false);
            foreach (var r in new[] { inner, outer })
            {
                var mesh = r.sharedMesh;
                r.bones = new[] { a, b };
                mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
                mesh.triangles = Enumerable.Range(0, mesh.vertexCount).ToArray();
                mesh.boneWeights = Enumerable.Range(0, mesh.vertexCount).Select(i =>
                    new BoneWeight { boneIndex0 = i < mesh.vertexCount - 3 ? 0 : 1, weight0 = 1 }).ToArray();
            }
            var normals = inner.sharedMesh.normals;
            normals[6] = normals[7] = normals[8] = Vector3.back;
            inner.sharedMesh.normals = normals;
            var c = Contact(inner, outer);
            var rig = new ContactRig(root.transform, c);
            ContactSurface Skin() => new(new SurfaceGraph(inner), inner, rig, c, true, null);
            var body = Skin();
            var cloth = new ContactSurface(new SurfaceGraph(outer), outer, rig, c, false, null);
            var fit = new GarmentFit(cloth, new[] { body }, c, 0);
            bool Far(SurfaceContact p) => refine ? p.Depth.ContainsKey(1) : p.Planes.Any(row => row.A == 3);
            // Sharing a fork elsewhere on the same renderer isn't sufficient.
            Assert.IsTrue(Far(SurfaceContact.Find(body, fit, c, refine)));
            c.MaximumIndentMm = 50;
            var cache = new ContactProjection(body, fit, c, refine);
            var first = SurfaceContact.Find(body, fit, c, refine, cache);
            Assert.IsFalse(Far(first));
            Assert.IsTrue(refine ? first.Depth.ContainsKey(0) : first.Planes.Any(row => row.A == 0));
            var points = inner.sharedMesh.vertices;
            for (int i = 6; i <= 8; i++) points[i].x += .09f;
            inner.sharedMesh.vertices = points;
            var moved = Skin();
            Assert.IsTrue(Far(SurfaceContact.Find(moved, fit, c, refine)));
            Assert.IsTrue(Far(SurfaceContact.Find(moved, fit, c, refine, cache)));
        }

        [Test]
        public void BoneFilterUsesBarycentricMassInsteadOfTheNearestVertex()
        {
            var a = new ContactBranch(1, 2, 1);
            var b = new ContactBranch(1, 3, 1);
            Assert.IsFalse(a.Conflicts(ContactBranch.Sample(b, b, a, new Vector3(.4f, .3f, .3f))));
            Assert.IsTrue(a.Conflicts(ContactBranch.Sample(b, a, b, new Vector3(.5f, .1f, .4f))));
            Assert.IsFalse(a.Conflicts(new ContactBranch(4, 5, 1)));
        }

#if MFD_MA
        [Test]
        public void BoneFilterMatchesPrefixedMergeArmatureBeforeAndAfterRebinding()
        {
            root.AddComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
            var (c, a, _) = ForkContact();
            var copy = new GameObject("Copy").transform;
            copy.SetParent(root.transform, false);
            var duplicate = new GameObject("Pre_" + a.name + "_Post").transform;
            duplicate.SetParent(copy, false);
            c.OuterMeshes[0].bones = new[] { duplicate };
            Assert.IsTrue(ProjectFork(c).Planes.Any(p => p.A == 3));
            var merge = copy.gameObject.AddComponent<ModularAvatarMergeArmature>();
            merge.prefix = "Pre_";
            merge.suffix = "_Post";
            merge.mergeTarget.Set(a.parent.gameObject);
            var before = ProjectFork(c).Planes;
            Assert.IsNotEmpty(before);
            Assert.IsTrue(before.All(p => p.A == 0));
            c.OuterMeshes[0].bones = new[] { a };
            Object.DestroyImmediate(copy.gameObject);
            CollectionAssert.AreEqual(before, ProjectFork(c).Planes);
        }
#endif
    }
}
