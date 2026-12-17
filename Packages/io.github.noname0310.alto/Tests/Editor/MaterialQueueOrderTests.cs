using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.Meshes;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        [TestCase(999, 1000, false)]
        [TestCase(1999, 2000, false)]
        [TestCase(2000, 2001, true)]
        [TestCase(2000, 2002, true)]
        [TestCase(2000, 2003, false)]
        [TestCase(2449, 2450, false)]
        [TestCase(2499, 2500, true)]
        [TestCase(2500, 2501, false)]
        [TestCase(2999, 3000, false)]
        [TestCase(3000, 3002, true)]
        [TestCase(3999, 4000, false)]
        [TestCase(5000, 5001, false)]
        public void NearbyQueuesRespectBuiltInBandsAndBoundTheWholeGroup(int low, int high, bool permitted)
        {
            Assert.That(MaterialQueueOrder.InRange(low, high), Is.EqualTo(permitted));
            Assert.That(MaterialQueueOrder.InRange(high, low), Is.False);
        }

        [TestCase(false, false, 0)]
        [TestCase(false, true, 0)]
        [TestCase(true, false, 2)]
        [TestCase(true, true, 2)]
        public void NearbyQueuesUsePrimitiveOrderAndKeepOriginalAssets(bool allowed, bool route, int expected)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Avatar"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var shader = Fixture();
            var low = Own(new Material(shader));
            var mid = Own(new Material(low) { renderQueue = 2001 });
            var high = Own(new Material(low) { renderQueue = 2002 });
            var far = Own(new Material(low) { renderQueue = 2004 });
            if (route)
            {
                mid.SetFloat("_Power", .25f);
                high.SetFloat("_Power", .75f);
            }
            var input = new[] { high, mid, low, far };
            renderer.sharedMaterials = input;
            var triangles = mesh.GetTriangles(0).Concat(mesh.GetTriangles(1)).ToArray();
            mesh.subMeshCount = 4;
            for (int i = 0; i < input.Length; ++i) mesh.SetTriangles(triangles.Skip(i * 3).Take(3).ToArray(), i);
            var sorted = new[] { 2, 1, 0 }.SelectMany(i => mesh.GetTriangles(i)).ToArray();
            var before = Pixels(mesh, false, input);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, allowed ? MeshOptimizationPermissions.ExternalRenderQueueChanges :
                MeshOptimizationPermissions.MaterialSlotReordering | MeshOptimizationPermissions.RepeatedPassReordering);
            var log = new List<string>();
            int Apply() => MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, obj => Own(obj), log).Count;
            Assert.That(Apply(), Is.EqualTo(expected), string.Join("\n", log));
            Assert.That(Apply(), Is.Zero);
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(input.Length - expected));
            Assert.That(low.renderQueue, Is.EqualTo(2000));
            Assert.That(high.renderQueue, Is.EqualTo(2002));
            Assert.That(mid.renderQueue, Is.EqualTo(2001));
            Assert.That(far.renderQueue, Is.EqualTo(2004));
            Assert.That(renderer.sharedMaterials.Last(), Is.SameAs(far));
            if (!allowed) return;
            Assert.That(renderer.sharedMaterial.renderQueue, Is.EqualTo(2000));
            if (!route)
            {
                Assert.That(renderer.sharedMaterial, Is.SameAs(low));
                Assert.That(renderer.sharedMesh.vertexCount, Is.EqualTo(mesh.vertexCount));
                Assert.That(renderer.sharedMesh.colors32, Is.Empty);
                CollectionAssert.AreEqual(sorted, renderer.sharedMesh.GetTriangles(0));
            }
            else
            {
                var positions = renderer.sharedMesh.vertices;
                CollectionAssert.AreEqual(sorted.Select(i => mesh.vertices[i]),
                    renderer.sharedMesh.GetTriangles(0).Select(i => positions[i]));
            }
            CollectionAssert.AreEqual(before, Pixels(renderer.sharedMesh, false, renderer.sharedMaterials));
        }

        [TestCase("Before", true)]
        [TestCase("After", true)]
        [TestCase("Low", false)]
        [TestCase("High", false)]
        [TestCase("Middle", false)]
        [TestCase("Swap", false)]
        [TestCase("Stencil", false)]
        [TestCase("ForwardAdd", false)]
        [TestCase("Always", false)]
        [TestCase("ShadowCaster", true)]
        public void NearbyQueuesRejectAmbiguousAvatarOrderEvenWithOtherPermissions(string kind, bool permitted)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Avatar"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var source = Source.Replace("\r", "");
            if (kind == "ForwardAdd" || kind == "Always" || kind == "ShadowCaster")
            {
                int start = source.IndexOf(" Pass {", StringComparison.Ordinal);
                int end = source.IndexOf("\n}\nFallback", StringComparison.Ordinal);
                string pass = source.Substring(start, end - start).Replace("Name \"BASE\"",
                    "Name \"AUX\"\n    Tags { \"LightMode\"=\"" + kind + "\" }");
                source = source.Insert(end, "\n" + pass);
            }
            var shader = Fixture(source);
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var low = Own(new Material(shader));
            var high = Own(new Material(low) { renderQueue = 2002 });
            high.SetFloat("_Power", .7f);
            if (kind == "Stencil") high.SetFloat("_S", 1);
            renderer.sharedMaterials = new[] { high, low };
            var other = Own(new GameObject("Other"));
            other.transform.SetParent(root.transform, false);
            var spectator = other.AddComponent<SkinnedMeshRenderer>();
            spectator.sharedMesh = mesh;
            var gate = Own(new Material(low)
            {
                renderQueue = kind switch { "Low" => 2000, "Middle" => 2001, "High" => 2002, "Before" => 1999, _ => 2003 }
            });
            spectator.sharedMaterial = gate;
            other.SetActive(false);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.All);
            var log = new List<string>();
            var inputs = Observe(root);
            if (kind == "Swap")
            {
                var slot = EditorCurveBinding.PPtrCurve("Other", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");
                var clip = Own(new AnimationClip());
                var middle = Own(new Material(low) { renderQueue = 2001 });
                AnimationUtility.SetObjectReferenceCurve(clip, slot, new[] {
                    new ObjectReferenceKeyframe { time = 0, value = gate },
                    new ObjectReferenceKeyframe { time = 1, value = middle } });
                var controller = Own(new UnityEditor.Animations.AnimatorController());
                controller.AddLayer("Switch");
                Own(Own(controller.layers[0].stateMachine).AddState("Active")).motion = clip;
                var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
                var facts = new OptimizationAnalysis();
                var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
                inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, null, BuildTarget.StandaloneWindows64);
                Assert.That(inputs.Uses.Swaps, Is.Not.Empty);
            }
            var changes = MaterialDrawOptimization.Apply(inputs, MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, obj => Own(obj), log);
            Assert.That(changes.Count, Is.EqualTo(permitted ? 1 : 0), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(permitted ? 1 : 2));
            Assert.That(spectator.sharedMaterial, Is.SameAs(gate));
        }
    }
}
