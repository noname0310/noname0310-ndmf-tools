using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private Component TrimChain(Transform start, params Transform[] ignored)
        {
            const string name = "VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone";
            var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).FirstOrDefault(t => t != null);
            if (type == null)
                Assert.Ignore("Requires the VRChat Avatars SDK.");
            var holder = new GameObject("Physics");
            holder.transform.SetParent(root.transform, false);
            var pb = holder.AddComponent(type);
            type.GetField("rootTransform").SetValue(pb, start);
            type.GetField("ignoreTransforms").SetValue(pb, new List<Transform>(ignored));
            type.GetField("endpointPosition").SetValue(pb, Vector3.down * .01f);
            var mode = type.GetField("multiChildType");
            mode.SetValue(pb, Enum.Parse(mode.FieldType, "Ignore"));
            return pb;
        }

        [Test]
        public void SimulatedForkRelaxesTheKnotButSkipsIgnoredAndSharedBones()
        {
            var body = Body();
            var knot = Clothing();
            var c = Contact(body, knot);
            Assert.IsTrue(c.RelaxPhysBoneTrim);
            c.TreatPhysBonesAsSoft = false;
            var fork = knot.rootBone;
            var branch = Clothing();
            var ignored = Clothing();
            branch.rootBone.SetParent(fork, false);
            ignored.rootBone.SetParent(fork, false);
            new GameObject("Other end").transform.SetParent(fork, false);
            TrimChain(fork, ignored.rootBone);
            ContactSurface Read(SMR r)
            {
                var s = new ContactSurface(new SurfaceGraph(r), r, new ContactRig(root.transform, c), c, false, null);
                EdgeInfluence.Apply(s, new EdgeProfile(c.HemWidthMm, c.EdgeFalloffMm, c.EdgeProfile,
                                                       ContactEdgeMode.Automatic, c.SelectedLoops));
                return s;
            }
            var active = Read(knot);
            Assert.AreEqual(0, active.Pressure[0]);
            Assert.AreEqual(0, active.FitPull(0));
            Assert.AreEqual(0, active.Edge[0]);
            Assert.AreEqual(0, Read(branch).FitPull(0));
            Assert.IsNull(Read(ignored).TrimSupport);
            c.RelaxPhysBoneTrim = false;
            c.TreatPhysBonesAsSoft = true;
            var original = Read(knot);
            Assert.IsNull(original.TrimSupport);
            Assert.AreEqual(1, original.FitPull(0));
            Assert.AreEqual(1, original.Edge[0]);
            c.RelaxPhysBoneTrim = true;
            body.bones = knot.bones;
            Assert.IsNull(Read(knot).TrimSupport);
            Assert.AreEqual(0, Read(branch).FitPull(0));
        }

        [Test]
        public void OnlyMovingChainsAndTheirWeightedTipsAffectTrim()
        {
            var r = Clothing();
            var c = Contact(Body(), r);
            var pb = TrimChain(r.rootBone);
            pb.GetType().GetField("endpointPosition").SetValue(pb, Vector3.zero);
            float[] Support() => new ContactRig(root.transform, c).TrimSupport(new SurfaceGraph(r), r);
            Assert.IsNull(Support());
            var end = new GameObject("Tip").transform;
            end.SetParent(r.rootBone, false);
            end.localPosition = Vector3.up * .01f;
            r.bones = new[] { end };
            Assert.AreEqual(0, Support()[0]);
            pb.gameObject.tag = "EditorOnly";
            Assert.IsNull(Support());
        }

        [Test]
        public void IntermediateTrimUsesSkinWeightsAndLeavesTheBaseUnchanged()
        {
            var body = Clothing(0);
            var lining = Clothing(.001f);
            var c = Contact(body, Clothing(.002f));
            Interleave(c, .5f, lining);
            TrimChain(lining.rootBone);
            lining.bones = new[] { lining.rootBone, body.rootBone };
            lining.sharedMesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            lining.sharedMesh.boneWeights = new[] {
                new BoneWeight { boneIndex0 = 1, weight0 = 1 },
                new BoneWeight { boneIndex0 = 0, weight0 = .5f, boneIndex1 = 1, weight1 = .5f },
                new BoneWeight { boneIndex0 = 0, weight0 = 1 }
            };
            var rig = new ContactRig(root.transform, c);
            var layer = new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null);
            Assert.AreEqual(1, layer.Pressure[0]);
            Assert.That(layer.Pressure[1], Is.EqualTo(.5f).Within(.001f));
            Assert.AreEqual(0, layer.Pressure[2]);
            Assert.IsNull(layer.TrimLinks);
            Assert.IsNull(new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null).TrimSupport);
        }

        [Test]
        public void LooseTrimStillResolvesActualPenetration()
        {
            var body = Body();
            var r = Clothing(-.001f);
            var c = Contact(body, r);
            c.ResolvePenetration = true;
            c.PullOuterMeshIn = true;
            TrimChain(r.rootBone);
            Solve(c);
            Assert.Less(Bake(body).Average(p => p.z), -.001f);
            Assert.That(Bake(r).Average(p => p.z), Is.EqualTo(-.001f).Within(1e-6f));
        }

        [Test]
        public void AThinSeamCanDriveTrimWithoutACompleteRigidTriangle()
        {
            var r = Renderer("Hem", new[] { Vector3.zero, Vector3.right * .002f, Vector3.up * .006f });
            var graph = new SurfaceGraph(r);
            var support = new float[] { 1, 0, 0 };
            var links = GarmentTrim.Bind(graph, support, true);
            Assert.That(support[1], Is.InRange(.5f, 1f));
            Assert.That(support[2], Is.EqualTo(0).Within(1e-6f));
            Assert.AreEqual(2, links.Length);
            var delta = new[] { Vector3.up, Vector3.zero, Vector3.zero };
            Assert.Greater(links[0].Follow(delta, 1).y, links[1].Follow(delta, 1).y);
            Assert.Greater(links[1].Follow(delta, 1).y, 0);
        }

        [Test]
        public void MotionTransferHonorsPinsAndClearanceWithoutFadingTwiceByBodyCapture()
        {
            var r = Renderer("Hem", new[] { Vector3.zero, Vector3.right * .002f, Vector3.up * .003f });
            var c = Contact(Body(), r);
            c.PullOuterMeshIn = true;
            c.FitStrength = 1;
            c.MaximumPullMm = 5;
            c.ClearanceMm = .5f;
            var trim = new GameObject("Trim").transform;
            trim.SetParent(root.transform, false);
            TrimChain(trim);
            r.bones = new[] { r.rootBone, trim };
            r.sharedMesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            r.sharedMesh.boneWeights = new[] {
                new BoneWeight { boneIndex0 = 0, weight0 = 1 },
                new BoneWeight { boneIndex0 = 1, weight0 = 1 },
                new BoneWeight { boneIndex0 = 1, weight0 = 1 }
            };
            var s = new ContactSurface(new SurfaceGraph(r), r, new ContactRig(root.transform, c), c, false, null);
            s.Pin[2] = 1;
            var valid = new[] { 1f, 0f, 1f };
            var gaps = new[] { .004f, .001f, .003f };
            var motion = new[] { Vector3.back * .002f, Vector3.zero, Vector3.zero };
            GarmentTrim.Follow(s, c, valid, gaps, new float[3], motion);
            Assert.Less(motion[1].z, -.001f);
            Assert.AreEqual(Vector3.zero, motion[2]);
            valid[1] = 1;
            GarmentTrim.Follow(s, c, valid, gaps, new float[3], motion);
            Assert.That(motion[1].z, Is.EqualTo(-.0005f).Within(1e-6f));
            Assert.AreEqual(Vector3.zero, motion[2]);
            Assert.AreEqual(Vector3.back * .002f, motion[0]);
        }

        [Test]
        public void TrimWithZeroDirectPressureStillFollowsDuringDrag()
        {
            var r = Renderer("Fabric", new[] {
                new Vector3(-.03f, -.03f, .003f), new Vector3(.03f, -.03f, .003f), new Vector3(0, .03f, .003f),
                new Vector3(0, 0, .0035f), new Vector3(.001f, 0, .005f), new Vector3(0, .002f, .009f)
            });
            r.sharedMesh.triangles = Enumerable.Range(0, 6).ToArray();
            var trim = new GameObject("Trim").transform;
            trim.SetParent(root.transform, false);
            TrimChain(trim);
            r.bones = new[] { r.rootBone, trim };
            r.sharedMesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            r.sharedMesh.boneWeights = Enumerable.Range(0, 6)
                .Select(i => new BoneWeight { boneIndex0 = i < 3 ? 0 : 1, weight0 = 1 }).ToArray();
            var c = Contact(Body(), r);
            c.PullOuterMeshIn = true;
            using var preview = new ContactDragPreview(c);
            var batch = new ContactBatch(c, root.transform, 0) { Drag = preview };
            try
            {
                batch.Run();
                preview.Register();
                var garment = batch.Outputs.Single(o => o.Original == r);
                var exact = garment.Result.vertices;
                ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { Fit = 0 });
                Assert.NotNull(garment.Draft);
                Assert.Greater(garment.Draft.vertices[5].z, exact[5].z + .0001f);
                ContactDragPreview.End(c);
                Assert.IsNull(garment.Draft);
                CollectionAssert.AreEqual(exact, garment.Result.vertices);
            }
            finally
            {
                foreach (var output in batch.Outputs)
                    output.Restore();
            }
        }

        [Test]
        public void TrimFollowsNearbyFabricAcrossAnUnweldedSeamWithoutPullingAnUnattachedPanel()
        {
            var r = Renderer("Fabric", new[] {
                new Vector3(-.03f, -.03f, 0), new Vector3(.03f, -.03f, 0), new Vector3(0, .03f, 0),
                new Vector3(0, 0, .0005f), new Vector3(.001f, 0, .002f), new Vector3(0, .002f, .006f),
                new Vector3(0, 0, .008f), new Vector3(.001f, 0, .009f), new Vector3(0, .002f, .01f)
            });
            r.sharedMesh.triangles = Enumerable.Range(0, 9).ToArray();
            var g = new SurfaceGraph(r);
            var support = new float[] { 1, 1, 1, 0, 0, 0, 0, 0, 0 };
            var links = GarmentTrim.Bind(g, support, true);
            Assert.Greater(support[3], support[4]);
            Assert.That(support[4], Is.EqualTo(.5f).Within(.001f));
            Assert.AreEqual(0, support[5]);
            CollectionAssert.AreEqual(new[] { 3, 4, 5 }, links.Select(x => x.Vertex));
            var movement = new Vector3[g.Count];
            movement[0] = movement[1] = movement[2] = Vector3.right * .002f;
            Assert.That(links[0].Follow(movement, 1).x, Is.EqualTo(.002f).Within(1e-6f));
            Assert.AreEqual(Vector3.zero, links[0].Follow(movement, 0));
            var draft = movement.Select(v => v.x).ToArray();
            foreach (var link in links)
            {
                link.FollowDraft(draft, 1);
                Assert.That(draft[link.Vertex], Is.EqualTo(link.Follow(movement, 1).x).Within(1e-6f));
            }
        }
    }
}
