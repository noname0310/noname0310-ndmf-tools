using System.Collections.Generic;
using nadena.dev.ndmf;
using Noname.AvatarTools.Build;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
#if NONAME_TEST_AAO
using AAO = Anatawa12.AvatarOptimizer;
#endif

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
#if NONAME_TEST_AAO
        private Component AddExternalMeshReader(string name)
        {
            var type = typeof(AAO.MergeSkinnedMesh).Assembly.GetType("Anatawa12.AvatarOptimizer." + name);
            if (type == null) Assert.Ignore(name + " unavailable in the installed version.");
            return renderer.gameObject.AddComponent(type);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExternalMeshInputs_OnlySharedSignalsNeedTheirOriginalNames(bool combine)
        {
            var second = PolicyChild("Second").AddComponent<SkinnedMeshRenderer>();
            second.sharedMesh = Mesh("Shared", "B");
            Mesh("Shared", "A");
            var merge = PolicyChild("Combined").AddComponent<AAO.MergeSkinnedMesh>();
            merge.Initialize(2);
            merge.MergeBlendShapes = combine;
            merge.SourceSkinnedMeshRenderers.Add(renderer);
            merge.SourceSkinnedMeshRenderers.Add(second);
            var inputs = PendingBlendShapeInputs.Read(root);
            foreach (var source in new[] { renderer, second })
            {
                var names = new HashSet<string>();
                inputs.Protect(source, names);
                CollectionAssert.AreEquivalent(combine ? new[] { "Shared" } : System.Array.Empty<string>(), names);
            }
        }

        [Test]
        public void ExternalMeshInputs_RegionReadsThePoseOfItsMergeSources()
        {
            Mesh("Independent");
            var merge = PolicyChild("Combined").AddComponent<AAO.MergeSkinnedMesh>();
            merge.Initialize(2);
            merge.SourceSkinnedMeshRenderers.Add(renderer);
            merge.gameObject.AddComponent<AAO.RemoveMeshInBox>().Initialize(1);
            var other = PolicyChild("Other").AddComponent<SkinnedMeshRenderer>();
            other.sharedMesh = renderer.sharedMesh;
            var inputs = PendingBlendShapeInputs.Read(root);
            Assert.That(inputs.ReadsInitialPose(renderer));
            Assert.That(inputs.ReadsInitialPose(other), Is.False);
            var names = new HashSet<string>();
            inputs.Protect(renderer, names);
            Assert.That(names, Is.Empty);
        }

        [Test]
        public void ExternalMeshInputs_ExplicitFreezeAndRenamePreserveOnlySelectedChannels()
        {
            Mesh("Frozen", "Original", "Independent");
            using (var freeze = new SerializedObject(AddExternalMeshReader("FreezeBlendShape")))
            {
                var keys = freeze.FindProperty("shapeKeysSet.mainSet");
                keys.arraySize = 1;
                keys.GetArrayElementAtIndex(0).stringValue = "Frozen";
                freeze.ApplyModifiedPropertiesWithoutUndo();
            }
            using (var rename = new SerializedObject(AddExternalMeshReader("RenameBlendShape")))
            {
                var map = rename.FindProperty("nameMap.mainSet");
                map.arraySize = 1;
                map.GetArrayElementAtIndex(0).FindPropertyRelative("key").stringValue = "Original";
                map.GetArrayElementAtIndex(0).FindPropertyRelative("value").stringValue = "Renamed";
                rename.ApplyModifiedPropertiesWithoutUndo();
            }
            var names = new HashSet<string>();
            PendingBlendShapeInputs.Read(root).Protect(renderer, names);
            CollectionAssert.AreEquivalent(new[] { "Frozen", "Original" }, names);
        }

        [TestCase("RemoveMeshByMask", "enabled")]
        [TestCase("RemoveMeshByUVTile", "removeTile0")]
        public void ExternalMeshInputs_TheSecondMaskFollowsItsMaterial(string component, string flag)
        {
            MaterialFixture(3, 3);
            using var reader = new SerializedObject(AddExternalMeshReader(component));
            var array = reader.FindProperty("materials");
            array.arraySize = 3;
            array.GetArrayElementAtIndex(1).FindPropertyRelative(flag).boolValue = true;
            reader.ApplyModifiedPropertiesWithoutUndo();
            RemoveFirstMaterialForExternalReader();
            reader.Update();
            array = reader.FindProperty("materials");
            Assert.AreEqual(2, array.arraySize);
            Assert.IsTrue(array.GetArrayElementAtIndex(0).FindPropertyRelative(flag).boolValue);
            Assert.IsFalse(array.GetArrayElementAtIndex(1).FindPropertyRelative(flag).boolValue);
        }

        [Test]
        public void ExternalMeshInputs_ToonGroupsLoseRemovedSlotsAndKeepCompactedIndices()
        {
            MaterialFixture(3, 3);
            using var reader = new SerializedObject(AddExternalMeshReader("MergeToonLitMaterial"));
            var groups = reader.FindProperty("merges");
            groups.arraySize = 2;
            var first = groups.GetArrayElementAtIndex(0).FindPropertyRelative("source");
            first.arraySize = 1;
            first.GetArrayElementAtIndex(0).FindPropertyRelative("materialIndex").intValue = 0;
            var second = groups.GetArrayElementAtIndex(1).FindPropertyRelative("source");
            second.arraySize = 3;
            for (int i = 0; i < 3; i++)
                second.GetArrayElementAtIndex(i).FindPropertyRelative("materialIndex").intValue = i;
            reader.ApplyModifiedPropertiesWithoutUndo();
            RemoveFirstMaterialForExternalReader();
            reader.Update();
            groups = reader.FindProperty("merges");
            Assert.AreEqual(1, groups.arraySize);
            var kept = groups.GetArrayElementAtIndex(0).FindPropertyRelative("source");
            Assert.AreEqual(2, kept.arraySize);
            for (int i = 0; i < 2; i++)
                Assert.AreEqual(i, kept.GetArrayElementAtIndex(i).FindPropertyRelative("materialIndex").intValue);
        }

        private void RemoveFirstMaterialForExternalReader()
        {
            var plan = MaterialSlotPlan.Create(renderer, new[]
            {
                new MaterialExclusion { Renderer = renderer, Slot = 0, Mode = MaterialRemovalMode.RemoveSubMeshGeometry }
            });
            plan.Apply(new BuildContext(root, null));
            Track(renderer.sharedMesh);
        }
#endif

        [TestCase(false)]
        [TestCase(true)]
        public void ExternalMeshInputs_ReductionCanOnlyAuthorizeFullyInertChannels(bool excluded)
        {
            var source = Mesh("Inert", "Active");
            if (excluded) root.AddComponent<BlendShapeOptimizationExclude>().BlendShapes.Add("Inert");
            var provenance = LateShapeContext().GetState<OptimizationState>().Provenance;
            provenance.LockEarly();
            var output = Track(new Mesh { vertices = new[] { Vector3.up, Vector3.right } });
            Frame(output, "Inert", 100, Vector3.zero);
            Frame(output, "Active", 100, Vector3.right);
            renderer.sharedMesh = output;
            provenance.RecheckReducedOutputs(renderer, source);
            Assert.AreEqual(!excluded, provenance.TryGet(renderer, out var rules));
            if (excluded) return;
            Assert.NotNull(rules["Inert"]);
            Assert.Null(rules["Active"]);
        }

        [Test]
        public void ExternalMeshInputs_CannotAuthorizePartialOrUnknownContributors()
        {
            Mesh("One", "Two");
            var provenance = LateShapeContext().GetState<OptimizationState>().Provenance;
            provenance.LockEarly();
            Assert.IsTrue(provenance.TryGet(renderer, out var source));
            Mesh("Merged", "Other");
            var permissions = new Dictionary<string, BlendShapeProvenance.Rule>
            {
                ["Merged"] = BlendShapeProvenance.Rule.Intersect(source["One"], null)
            };
            provenance.RecordExternalMapping(renderer, permissions);
            Assert.IsFalse(provenance.TryGet(renderer, out _));
            permissions["Other"] = source["Two"];
            provenance.RecordExternalMapping(renderer, permissions);
            Assert.IsTrue(provenance.TryGet(renderer, out var output));
            Assert.IsNull(output["Merged"]);
            Assert.NotNull(output["Other"]);
        }
    }
}
