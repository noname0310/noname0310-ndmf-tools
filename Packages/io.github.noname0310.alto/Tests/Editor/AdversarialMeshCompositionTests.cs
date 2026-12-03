using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Meshes;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private sealed class ObservedTriangle
        {
            internal Material Material;
            internal Vector3 A, B, C;
        }

        // Observe what each material pass actually draws. This oracle does not
        // use the assembler's vertex, palette, submesh or blendshape remaps.
        private static List<ObservedTriangle> ObserveAssemblyDraws(IEnumerable<SkinnedMeshRenderer> parts)
        {
            var result = new List<ObservedTriangle>();
            foreach (var part in parts)
            {
                var vertices = AssemblyWorldVertices(part);
                var mesh = part.sharedMesh;
                var materials = part.sharedMaterials;
                for (int slot = 0; slot < materials.Length && mesh.subMeshCount != 0; slot++)
                {
                    var indices = mesh.GetIndices(Math.Min(slot, mesh.subMeshCount - 1));
                    for (int index = 0; index < indices.Length; index += 3)
                        result.Add(new ObservedTriangle { Material = materials[slot],
                            A = vertices[indices[index]], B = vertices[indices[index + 1]], C = vertices[indices[index + 2]] });
                }
            }
            return result;
        }

        private static void AssertAssemblyDraws(List<ObservedTriangle> expected, List<ObservedTriangle> actual, string replay)
        {
            Assert.That(actual.Count, Is.EqualTo(expected.Count), replay + ", draw multiplicity");
            foreach (var triangle in expected)
            {
                int match = actual.FindIndex(t => t.Material == triangle.Material &&
                    Vector3.Distance(t.A, triangle.A) < 4e-5f &&
                    Vector3.Distance(t.B, triangle.B) < 4e-5f && Vector3.Distance(t.C, triangle.C) < 4e-5f);
                Assert.That(match, Is.GreaterThanOrEqualTo(0), replay + ", material or oriented triangle changed");
                actual.RemoveAt(match);
            }
        }

        [TestCase(20261203, false)] [TestCase(20261203, true)]
        [TestCase(7919, false)] [TestCase(7919, true)]
        public void AdversarialMeshCompositionMatchesNativeSkinningAcrossRepeatedMerges(int seed, bool mergeSlots)
        {
            var random = new System.Random(seed);
            for (int sample = 0; sample < 48; sample++)
            {
                int firstOwned = objects.Count;
                try
                {
                    var bones = Enumerable.Range(0, 3).Select(i => PolicyChild("Bone " + i).transform).ToArray();
                    bones[1].SetParent(bones[0], false); bones[2].SetParent(bones[1], false);
                    bones[1].localPosition = Vector3.up * .13f;
                    bones[2].localRotation = Quaternion.Euler(11, -23, 7);
                    var parts = Enumerable.Range(0, 3).Select(i =>
                        AssemblyPart("Input " + i, bones, Vector3.right * (i * .7f))).ToArray();
                    var palette = new[] { parts[0].sharedMaterial, parts[1].sharedMaterial };
                    for (int source = 0; source < parts.Length; source++)
                    {
                        var part = parts[source]; var mesh = part.sharedMesh;
                        mesh.Clear();
                        mesh.vertices = Enumerable.Range(0, 9).Select(v =>
                            new Vector3(v % 3 * .2f, v / 3 * .15f, (v % 2) * .03f)).ToArray();
                        mesh.normals = Enumerable.Repeat(Vector3.back, 9).ToArray();
                        mesh.bindposes = bones.Select(b => b.worldToLocalMatrix * part.localToWorldMatrix).ToArray();
                        mesh.boneWeights = Enumerable.Range(0, 9).Select(v => new BoneWeight {
                            boneIndex0 = v % 3, weight0 = .75f, boneIndex1 = (v + 1) % 3, weight1 = .25f }).ToArray();
                        mesh.subMeshCount = 1 + random.Next(3);
                        for (int slot = 0; slot < mesh.subMeshCount; slot++)
                            mesh.SetTriangles(slot == 0 ? new[] { 1, 3, 4 } : slot == 1 ?
                                new[] { 3, 7, 4 } : new[] { 4, 7, 8 }, slot);
                        var deltas = Enumerable.Range(0, 9).Select(v => new Vector3(v * .002f, 0, .01f)).ToArray();
                        mesh.AddBlendShapeFrame("Shared name", 35, deltas, null, null);
                        mesh.AddBlendShapeFrame("Shared name", 100, deltas.Select(d => d * 3).ToArray(), null, null);
                        // Two renderers deliberately alias one mesh while retaining
                        // independent weights, material counts and transforms.
                        if (source == 1 && sample % 2 == 0) part.sharedMesh = parts[0].sharedMesh;
                        part.SetBlendShapeWeight(0, new[] { -25f, 42f, 145f }[source]);
                        part.sharedMaterials = Enumerable.Range(0, part.sharedMesh.subMeshCount + random.Next(3))
                            .Select(_ => palette[random.Next(palette.Length)]).ToArray();
                    }
                    var authoredMeshes = parts.Select(p => p.sharedMesh).ToArray();
                    var verticesBefore = authoredMeshes.Select(m => m.vertices).ToArray();
                    var indicesBefore = authoredMeshes.Select(m => m.triangles).ToArray();
                    var weightsBefore = parts.Select(p => p.GetBlendShapeWeight(0)).ToArray();
                    bool trim = sample % 3 != 0;
                    using var first = SkinnedMeshAssembler.Create(parts.Take(2).ToArray(), mergeSlots, removeUnusedData: trim);
                    var intermediate = AssemblyOutput(first);
                    using var second = SkinnedMeshAssembler.Create(new[] { intermediate, parts[2] }, mergeSlots, removeUnusedData: !trim);
                    var output = AssemblyOutput(second);
                    for (int pose = 0; pose < 4; pose++)
                    {
                        bones[0].localPosition = new Vector3(pose * .02f, -.03f * pose, .01f);
                        bones[0].localRotation = Quaternion.Euler(17 * pose, -13 * pose, 23 * pose);
                        bones[0].localScale = pose == 3 ? new Vector3(-.7f, 1.4f, .9f) : Vector3.one;
                        bones[1].localRotation = Quaternion.Euler(-11 * pose, 29 * pose, 3 * pose);
                        bones[1].localScale = pose == 2 ? Vector3.zero : new Vector3(.8f, 1.2f, 1);
                        AssertAssemblyDraws(ObserveAssemblyDraws(parts), ObserveAssemblyDraws(new[] { output }),
                            "seed=" + seed + ", sample=" + sample + ", pose=" + pose + ", mergeSlots=" + mergeSlots);
                    }
                    for (int i = 0; i < parts.Length; i++)
                    {
                        Assert.That(parts[i].sharedMesh, Is.SameAs(authoredMeshes[i]));
                        Assert.That(parts[i].sharedMesh.vertices, Is.EqualTo(verticesBefore[i]));
                        Assert.That(parts[i].sharedMesh.triangles, Is.EqualTo(indicesBefore[i]));
                        Assert.That(parts[i].GetBlendShapeWeight(0), Is.EqualTo(weightsBefore[i]));
                    }
                }
                finally
                {
                    for (int i = objects.Count - 1; i >= firstOwned; i--) if (objects[i] != null) Object.DestroyImmediate(objects[i]);
                    objects.RemoveRange(firstOwned, objects.Count - firstOwned);
                }
            }
        }
    }
}
