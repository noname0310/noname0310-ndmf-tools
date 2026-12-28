using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Editor;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tests
{
    public sealed partial class NormalFieldOffsetTests
    {
        private static ContactWeights Skin(int joint)
        {
            var result = new ContactWeights();
            result.Add(joint, 1);
            return result;
        }

        [TestCase(0, 0)]
        [TestCase(1, 0)]
        [TestCase(2, 1)]
        public void CloseSheetsPreferKnownSkinOnlyWithinTheGap(int joint, int expected)
        {
            var p = new Vector3[6];
            for (int i = 0; i < 2; i++)
            {
                var offset = Vector3.back * (i * .0005f);
                p[3 * i] = new Vector3(-.01f, -.01f, 0) + offset;
                p[3 * i + 1] = new Vector3(.01f, -.01f, 0) + offset;
                p[3 * i + 2] = new Vector3(0, .01f, 0) + offset;
            }
            var f = Enumerable.Range(0, 6).ToArray();
            var tree = new SurfaceNormalField(p, Enumerable.Repeat(Vector3.forward, 6).ToArray(), f);
            var target = new ContactSupport(tree, p, f, null, f.Select(i => Skin(i / 3 + 1)).ToArray());
            var request = new SupportRequest(SupportUse.Fit, Vector3.forward, default, Skin(joint), true);
            var point = Vector3.forward * .001f;
            Assert.IsTrue(target.Find(point, .005f, request, out var hit));
            Assert.AreEqual(expected, hit.Face);
            Assert.IsTrue(target.Find(point, .0011f, request, out hit));
            Assert.AreEqual(0, hit.Face);
        }

        private static (Vector3[] points, int[] faces, Vector3[] normals) OverlappingBoxes()
        {
            var p = new List<Vector3>();
            var f = new List<int>();
            var n = new List<Vector3>();
            void Box(Vector3 center)
            {
                int start = p.Count;
                for (int i = 0; i < 8; i++)
                {
                    var v = new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1);
                    p.Add(center + v * .01f);
                    n.Add(v.normalized);
                }
                foreach (int i in new[] { 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4,
                                           2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5 })
                    f.Add(i + start);
            }
            Box(Vector3.zero);
            Box(new Vector3(.002f, .003f, .012f));
            return (p.ToArray(), f.ToArray(), n.ToArray());
        }

        [Test]
        public void BuriedSheetIsNotAnExteriorSupportAndRefitResetsTheFold()
        {
            var (points, faces, normals) = OverlappingBoxes();
            var field = new SurfaceNormalField(points, normals, faces);
            var support = new ContactSupport(field, points, faces, null, null);
            var pt = new Vector3(.001f, -.002f, .0101f);
            Assert.IsTrue(field.Enclosed(pt));
            Assert.IsFalse(field.Enclosed(pt + Vector3.forward * .013f));
            var request = new SupportRequest(SupportUse.Skin, Vector3.forward, default, default, true);
            Assert.IsFalse(support.Find(pt, .002f, request, out _));
            var fit = new SupportRequest(SupportUse.Fit, Vector3.forward, default, default, true);
            Assert.IsTrue(support.Find(pt, .002f, fit, out _));
            var next = points.Select((v, i) => i < 8 ? v : v + Vector3.forward * .04f).ToArray();
            var moved = field.Refit(next, normals, faces);
            var refit = new ContactSupport(moved, next, faces, null, null);
            Assert.IsFalse(moved.Enclosed(pt));
            Assert.IsTrue(refit.Find(pt, .002f, request, out _));
            Assert.IsTrue(field.Enclosed(pt));
        }

        [TestCase(true, false, 1, true)]
        [TestCase(true, true, 1, false)]
        [TestCase(false, false, 1, false)]
        [TestCase(true, false, 0, false)]
        public void FoldReliefRespectsVisibilityPinsAndResolution(bool resolve, bool pin, int mask, bool expected)
        {
            var (points, faces, normals) = OverlappingBoxes();
            var body = Renderer("Folded", points, normals);
            body.sharedMesh.triangles = faces;
            var garment = Renderer("Panel", new[]
            {
                new Vector3(.001f, .002f, .020f), new Vector3(.003f, .002f, .020f),
                new Vector3(.002f, .004f, .020f)
            });
            var c = Contact(body, garment);
            c.ResolvePenetration = resolve;
            c.MaximumIndentMm = 10;
            c.CaptureMm = 12;
            c.ClearanceMm = 0;
            var rig = new ContactRig(root.transform, c);
            var low = new ContactSurface(new SurfaceGraph(body), body, rig, c, true, null);
            if (pin) System.Array.Fill(low.Pin, 1f);
            var high = new ContactSurface(new SurfaceGraph(garment), garment, rig, c, false, null);
            var shell = new GarmentFit(high, new[] { low }, c, 1);
            var projection = SurfaceContact.Find(low, shell, c, false);
            Assert.IsNotEmpty(projection.Planes);
            var inputs = new ContactSolveInputs(c, new[] { low }, new[] { shell }, new[] { c },
                                                new[] { new[] { projection } });
            var solution = new ContactSolution(new ContactSolver(low, System.Array.Empty<SurfaceContact>(), c));
            new FoldClearance.Pass(inputs).Apply(mask, new[] { solution }, null);
            Assert.AreEqual(expected, solution.Delta.Any(x => x.sqrMagnitude > 1e-10f));
            Assert.LessOrEqual(solution.Delta.Max(x => x.magnitude), .01001f);
        }

        [Test]
        public void FoldWindowsKeepPressureAndVertexMotionIsolatedAcrossSwitches()
        {
            var (points, faces, normals) = OverlappingBoxes();
            var body = Renderer("Folded", points, normals);
            body.sharedMesh.triangles = faces;
            var lining = Clothing(.024f);
            var panels = Enumerable.Range(0, 3).Select(i => Renderer("Panel" + i, new[]
            {
                new Vector3(.001f, .002f, .020f - i * .001f),
                new Vector3(.003f, .002f, .020f - i * .001f),
                new Vector3(.002f, .004f, .020f - i * .001f)
            })).ToArray();
            var c = Contact(body, panels);
            Interleave(c, .5f, lining);
            c.ResolvePenetration = true;
            c.MaximumIndentMm = 10;
            c.CaptureMm = 12;
            var rig = new ContactRig(root.transform, c);
            ContactSurface Input(SkinnedMeshRenderer r, bool inner) =>
                new ContactSurface(new SurfaceGraph(r), r, rig, c, inner, null);
            var bodies = new[] { Input(body, true), Input(lining, true) };
            var shells = panels.Select((r, j) => new GarmentFit(Input(r, false), bodies, c, 1 << j)).ToArray();
            var rows = bodies.Select(b => shells.Select(g => SurfaceContact.Find(b, g, c, false)).ToArray()).ToArray();
            var inputs = new ContactSolveInputs(c, bodies, shells, panels.Select(_ => c).ToArray(), rows,
                                                new[] { 0, 1 }, new[] { 0, 8 });
            var serial = new ContactMaskSolver(inputs, 0, true, true, null, null);
            var window = new ContactMaskSolver(inputs, 0, true, true, new ContactPressureCache(), null);
            // Interleave masks with and without the lining, then reuse all workspaces.
            var masks = Enumerable.Range(0, 16).Select(i => (i >> 1) | ((i & 1) << 3)).ToArray();
            foreach (int mask in masks)
            {
                serial.Schedule(mask);
                window.Schedule(mask);
            }
            var expected = masks.Select(mask => serial.Solve(mask, default).GetAwaiter().GetResult()).ToArray();
            Assert.IsTrue(expected.Any(m => m.Bodies[0].Delta.Any(v => v.sqrMagnitude > 1e-10f)));
            var actual = new ContactMotions[masks.Length];
            for (int i = 0; i < masks.Length; i++)
            {
                window.PrepareWindow(masks, i);
                actual[i] = window.Solve(masks[i], default).GetAwaiter().GetResult();
            }
            for (int i = 0; i < masks.Length; i++)
            {
                Assert.AreEqual(expected[i].GapError, actual[i].GapError);
                for (int j = 0; j < bodies.Length; j++)
                    Assert.AreEqual(expected[i].Bodies[j].Delta, actual[i].Bodies[j].Delta);
            }
        }

        [Test]
        public void BatchedInteriorQueriesMatchIndividualSamplesAcrossRefits()
        {
            var (points, faces, normals) = OverlappingBoxes();
            var original = new SurfaceNormalField(points, normals, faces);
            var probe = new SurfaceNormalField.FoldProbe(original, faces);
            var samples = Enumerable.Range(0, 2107).Select(i =>
                new Vector3((i % 5 - 2.1f) * .0045f, (i % 7 - 3.4f) * .0036f, (i % 120) * .00035f - .0145f)).ToArray();
            var ids = Enumerable.Range(0, samples.Length).ToArray();
            var hits = new SurfaceNormalField.InteriorSample[ids.Length];
            foreach (float move in new[] { 0f, .005f, -.002f, 0f })
            {
                var next = points.Select((v, i) => i < 8 ? v : v + Vector3.forward * move).ToArray();
                var tree = original.Refit(next, normals, faces);
                probe.Refit(next);
                int count = probe.Sample(ids, samples, .009f, hits);
                Assert.Greater(count, 0);
                int seen = 0;
                foreach (int i in ids)
                {
                    if (!tree.Closest(samples[i], .009f, out int f, out var bary, out _, out float d) ||
                        d < 1e-6f || !original.NearFold(f) || !tree.Enclosed(samples[i])) continue;
                    Assert.Less(seen, count);
                    var hit = hits[seen++];
                    Assert.AreEqual(i, hit.Vertex);
                    Assert.AreEqual(f, hit.Face);
                    Assert.AreEqual(d, hit.Distance, 1e-7f);
                    Assert.Less((bary - hit.Bary).sqrMagnitude, 1e-9f);
                }
                Assert.AreEqual(count, seen);
            }
        }
    }
}
