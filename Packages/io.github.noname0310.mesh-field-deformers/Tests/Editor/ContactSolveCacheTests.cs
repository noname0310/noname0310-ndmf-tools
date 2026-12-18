using System;
using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        [Test]
        public void ColdAndRepeatedParallelScansProduceIdenticalContactRows()
        {
            const int faces = 1103;
            var vertices = new Vector3[faces * 3];
            for (int i = 0; i < faces; i++)
            {
                var corner = new Vector3((i % 41 - 20) * .0027f, (i / 41 - 13) * .0021f, .0001f * (i % 9));
                vertices[i * 3] = corner;
                vertices[i * 3 + 1] = corner + new Vector3(.0021f, 0, .00001f);
                vertices[i * 3 + 2] = corner + new Vector3(0, .0016f, -.00002f);
            }
            var body = Renderer("Patch", vertices);
            body.sharedMesh.triangles = Enumerable.Range(0, vertices.Length).ToArray();
            var cover = Clothing(0);
            var c = Contact(body, cover);
            var rig = new ContactRig(root.transform, c);
            ContactSurface Surface(SMR r) => new ContactSurface(new SurfaceGraph(r), r, rig, c, true, null);
            var moving = Surface(body);
            var shell = new GarmentFit(Surface(cover));
            Assert.Greater(SurfaceWork.Count(moving.G.ContactTriangles.Length / 3), 1);
            ContactPlane[] Scan() => new SurfaceContact.Recheck(moving, shell, .0005f, .005f).Sample(moving.G.P);
            var first = Scan();
            Assert.Greater(first.Length, faces);
            Assert.IsTrue(first.Any(row => row.A > vertices.Length / 2));
            for (int i = 0; i < 3; i++) CollectionAssert.AreEqual(first, Scan());
        }

        [Test]
        public void PressureResidualRoundsOnlyAfterSubtractingThePlaneLimit()
        {
            var offsets = new[] { .002345f, -.000787f, .000413f };
            var set = new SurfaceContact { Planes = new ContactPlane[1] };
            var sets = new[] { set };
            for (int i = 1; i < 100; i++)
            {
                var w = new Vector3(i * .0065f, .224f, .071f);
                double value = (double)w.x * offsets[0] + (double)w.y * offsets[1] + (double)w.z * offsets[2];
                float limit = (float)(value - .000001);
                set.Planes[0] = new ContactPlane(0, 1, 2, w, limit, 0);
                Assert.AreEqual((float)(value - limit), ContactSolution.Maximum(sets, offsets));
            }
        }

        [Test]
        public void RefitRejectsFilteredFaceIdsOutsideReplacementBuffer()
        {
            var p = new[] { Vector3.zero, Vector3.right, Vector3.up };
            var n = Enumerable.Repeat(Vector3.forward, p.Length).ToArray();
            var original = new SurfaceNormalField(p, n, new[] { 0, 0, 0, 0, 1, 2 });
            var replaced = original.Refit(p, n, new[] { 0, 1, 2 });
            Assert.IsFalse(replaced.SameTraversal(original));
            Assert.IsTrue(replaced.Closest(Vector3.zero, .01f, out int face, out _, out _, out _));
            Assert.AreEqual(0, face);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SettlingATiltedFaceMeasuresClearanceAlongItsMotion(bool reversed)
        {
            var moving = Renderer("Patch", new[] { Vector3.zero, .002f * Vector3.right, .002f * Vector3.up });
            if (reversed)
                moving.sharedMesh.triangles = new[] { 0, 2, 1 };
            var cover = Clothing(0);
            var c = Contact(moving, cover);
            var rig = new ContactRig(root.transform, c);
            ContactSurface Surface(SMR r) => new ContactSurface(new SurfaceGraph(r), r, rig, c, true, null);
            var surface = Surface(moving);
            var sample = new SurfaceContact.Recheck(surface, new GarmentFit(Surface(cover)), .0005f, .006f);
            var tilted = surface.G.P.Select((v, i) => v + (i == 2 ? .003f : .001f) * Vector3.forward).ToArray();
            var rows = sample.Sample(tilted);
            Assert.IsNotEmpty(rows);
            Assert.AreEqual(-.0035f, rows.Min(p => p.Limit), 1e-6f);
            Assert.AreEqual(-.0015f, rows.Max(p => p.Limit), 1e-6f);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RepeatContactQueriesPreserveRowOrderWhenFacesLeaveAndReenter(bool release)
        {
            var patch = Clothing(0).sharedMesh.vertices;
            Vector3 Shift(Vector3 p, float x) => p + x * Vector3.right;
            var body = Renderer("Layer", patch.Concat(patch.Select(p => Shift(p, .3f))).ToArray());
            body.sharedMesh.triangles = new[] { 0, 1, 2, 3, 4, 5 };
            var lining = Body();
            var c = Contact(body, lining);
            var rig = new ContactRig(root.transform, c);
            var surface = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
            var fixedSurface = new GarmentFit(new ContactSurface(new SurfaceGraph(lining), lining, rig, c, true, null));
            var pull = release ? Enumerable.Repeat(.005f * Vector3.back, 6).ToArray() : null;
            var query = new SurfaceContact.Recheck(surface, fixedSurface, .0005f, .005f, pull);
            Vector3[] Pose(float offset) => surface.G.P.Select((p, i) =>
                p + Vector3.forward * (release ? -1 : 1) * (i < 3 ? offset : .001f)).ToArray();
            var initial = query.Sample(Pose(.001f));
            Assert.Greater(initial.Length, 0);
            foreach (float offset in new[] { -.025f, .003f, .001f })
            {
                var current = Pose(offset);
                var actual = query.Sample(current);
                var fresh = new SurfaceContact.Recheck(surface, fixedSurface, .0005f, .005f, pull);
                CollectionAssert.AreEqual(fresh.Sample(current), actual);
                Assert.IsTrue(actual.Any(r => r.A >= 3));
                Assert.AreEqual(offset > 0, actual.Any(r => r.A < 3));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CachedMotionsAreIndependentOfAnimationTerms(bool layered)
        {
            var inner = Clothing(0);
            inner.name = "Base";
            var a = Clothing(-.001f);
            var b = Clothing(-.002f);
            a.name = "A";
            b.name = "B";
            var c = Contact(inner, a, b);
            if (layered)
                Interleave(c, .5f, Clothing(.0001f));
            var cache = new ContactSolveCache(1024 * 1024);
            (Hash128 hash, int hits) Run(ContactSolveCache store, bool swap)
            {
                var (services, _, clip) = VirtualFX();
                clip.SetFloatCurve("A", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 0, 1, 1));
                clip.SetFloatCurve("B", typeof(SMR), "m_Enabled", AnimationCurve.Linear(0, 1, 1, 0));
                if (swap) c.OuterMeshes.Reverse();
                var batch = new ContactBatch(c, root.transform, 0, services) { Cache = store };
                batch.Run();
                var hash = new Hash128();
                hash.Append(batch.MaxResidual);
                hash.Append(batch.Shapes);
                foreach (var output in batch.Outputs)
                {
                    var mesh = output.Renderer.sharedMesh;
                    hash.Append(mesh.vertices);
                    hash.Append(mesh.normals);
                    var v = new Vector3[mesh.vertexCount];
                    var n = new Vector3[v.Length];
                    var t = new Vector3[v.Length];
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                    {
                        hash.Append(mesh.GetBlendShapeName(i));
                        mesh.GetBlendShapeFrameVertices(i, 0, v, n, t);
                        hash.Append(v);
                        hash.Append(n);
                        hash.Append(t);
                    }
                    output.Restore();
                }
                if (swap) c.OuterMeshes.Reverse();
                UnityEngine.Object.DestroyImmediate(root.GetComponent<Animator>());
                return (hash, batch.CachedMasks);
            }
            var expected = Run(null, false);
            Assert.AreEqual(expected.hash, Run(cache, false).hash);
            var warm = Run(cache, false);
            Assert.Greater(warm.hits, 0);
            Assert.AreEqual(expected.hash, warm.hash);
            Assert.AreEqual(Run(null, true).hash, Run(cache, true).hash);
            Assert.AreEqual(expected.hash, Run(cache, false).hash);
        }

        [Test]
        public void SolverCacheInvalidatesEffectiveLayerSettingsAndGeometry()
        {
            var body = Clothing(0);
            var lining = Clothing(-.0002f);
            var shell = Clothing(-.001f);
            var c = Contact(body, shell);
            var layer = Interleave(c, .5f, lining);
            var cache = new ContactSolveCache(1024 * 1024);
            int Run()
            {
                var batch = new ContactBatch(c, root.transform, 0) { Cache = cache };
                batch.Run();
                foreach (var output in batch.Outputs)
                    output.Restore();
                return batch.CachedMasks;
            }
            Assert.AreEqual(0, Run());
            Assert.AreEqual(1, Run());
            layer.GapMm += .125f;
            Assert.AreEqual(0, Run());
            layer.MeshSettings.Add(new ContactLayerMeshSettings { Renderer = lining, FixInitialPenetration = true });
            Assert.AreEqual(0, Run());
            layer.MeshSettings[0].SoftnessScale = .3f;
            Assert.AreEqual(0, Run());
            Assert.AreEqual(1, Run());
            c.InnerMeshSettings.Add(new ContactLayerMeshSettings { Renderer = body, SoftnessScale = .8f });
            Assert.AreEqual(0, Run());
            Assert.AreEqual(1, Run());
            layer.Attachment *= .5f;
            Assert.AreEqual(0, Run());
            c.ContactSmoothing *= .75f;
            Assert.AreEqual(0, Run());
            c.RecoveryProfile = AnimationCurve.Linear(0, 0, 1, .3f);
            Assert.AreEqual(0, Run());
            body.transform.localPosition = Vector3.forward * .001f;
            body.rootBone.localPosition = body.transform.localPosition;
            Assert.AreEqual(0, Run());
            Assert.AreEqual(1, Run());
        }

        [Test]
        public void ContactSolveCacheRespectsBudgetAndRecency()
        {
            var empty = new ContactMotions(Array.Empty<ContactSolution>(), Array.Empty<Vector3[]>(), 0);
            var cache = new ContactSolveCache(2 * empty.Bytes);
            var a = Hash128.Compute("A");
            var b = Hash128.Compute("B");
            var c = Hash128.Compute("C");
            cache.Store(a, empty);
            cache.Store(b, empty);
            Assert.IsTrue(cache.TryGet(a, out _));
            cache.Store(c, empty);
            Assert.IsFalse(cache.TryGet(b, out _));
            var large = new ContactMotions(Array.Empty<ContactSolution>(), new[] { new Vector3[1024] }, 0);
            cache.Store(b, large);
            Assert.IsFalse(cache.TryGet(b, out _));
            Assert.IsTrue(cache.TryGet(a, out _));
            Assert.IsTrue(cache.TryGet(c, out _));
        }
    }
}
