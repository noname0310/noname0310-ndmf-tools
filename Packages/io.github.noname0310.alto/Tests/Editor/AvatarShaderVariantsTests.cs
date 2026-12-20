using System;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [Test]
        public void AvatarShaderVariants_OnlyProjectsLightingForCurrentUnmappedAvatar()
        {
            var index = FrameIndex();
            var scene = AvatarShaderVariants.ForPlayMode(root, index, true);
            Assert.That(scene.NoLightmaps && scene.NoInstancing, Is.True);
            Assert.That(scene.ForMaterial(true).NoInstancing, Is.False);
            Assert.That(AvatarShaderVariants.ForPlayMode(root, index, false).NoLightmaps, Is.False);
            Assert.That(AvatarShaderVariants.ForPlayMode(PolicyChild("Other"), index, true).NoLightmaps, Is.False);
            Assert.That(AvatarShaderVariants.ForPlayMode(root, null, true).NoInstancing, Is.False);
            var mapped = PolicyChild("Mapped").AddComponent<MeshRenderer>();
            mapped.gameObject.SetActive(false);
            mapped.lightmapIndex = 0;
            Assert.That(AvatarShaderVariants.ForPlayMode(root, index, true).NoLightmaps, Is.False);
            mapped.lightmapIndex = -1;
            mapped.realtimeLightmapIndex = 0;
            Assert.That(AvatarShaderVariants.ForPlayMode(root, index, true).NoLightmaps, Is.False);
        }

        [Test]
        public void AvatarShaderVariants_DynamicLightmapBindingsKeepLightingPermutations()
        {
            var clip = Clip();
            clip.SetCurve("", typeof(SkinnedMeshRenderer), "m_LightmapIndex", AnimationCurve.Linear(0, 0, 1, 1));
            var index = FrameIndex(clip);
            Assert.That(AvatarShaderVariants.ForPlayMode(root, index, true).NoLightmaps, Is.False);
        }
    }

    public class AvatarShaderVariantsTests
    {
        [Test]
        public void OnlyUnsavedUnmappedRenderProxiesAreLightingNeutral()
        {
            var root = new GameObject("Proxy") { hideFlags = HideFlags.DontSave };
            var other = new GameObject("Ordinary scene root");
            try
            {
                var child = new GameObject("Nested");
                child.transform.SetParent(root.transform, false);
                child.SetActive(false);
                child.AddComponent<SkinnedMeshRenderer>();
                var mesh = root.AddComponent<MeshRenderer>();
                var roots = new[] { root };
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.True);
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(new[] { root, other }), Is.False);
                mesh.lightmapIndex = 0;
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.False);
                mesh.lightmapIndex = -1;
                mesh.realtimeLightmapIndex = 1;
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.False);
                mesh.realtimeLightmapIndex = -1;
                child.isStatic = true;
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.False);
                child.isStatic = false;
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.True);
                child.AddComponent<Light>();
                Assert.That(AvatarShaderVariants.HasOnlyTransientProxies(roots), Is.False);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        private const string Shortcuts = "#pragma multi_compile_fwdbase\n#pragma multi_compile_instancing\n";

        [Test]
        public void NoBundleOrNoEvidenceKeepsTheOriginalInventory()
        {
            Assert.That(default(AvatarShaderVariants).ForPass(Shortcuts, PassType.ForwardBase).Excludes("LIGHTMAP_ON"), Is.False);
            var settings = new AvatarShaderVariants(true, true);
            Assert.That(settings.ForPass("", PassType.ForwardBase).Excludes("INSTANCING_ON"), Is.False);
            Assert.That(settings.ForPass(Shortcuts, PassType.ShadowCaster).Excludes("LIGHTMAP_ON"), Is.False);
            var projected = settings.ForMaterial(true).ForPass(Shortcuts, PassType.ForwardBase);
            Assert.That(projected.Excludes("INSTANCING_ON"), Is.False);
            Assert.That(projected.Excludes("LIGHTMAP_ON"), Is.True);
        }

        [Test]
        public void ReusablePassFactsStillHonorEachDrawAndEveryDirective()
        {
            var source = Shortcuts + "//" + new string('x', 17000) + "\n";
            var settings = new AvatarShaderVariants(true, true);
            var first = settings.ForPass(source, PassType.ForwardBase);
            Assert.That(first.NoLightmaps && first.NoInstancing, Is.True);
            var shadow = settings.ForPass(source, PassType.ShadowCaster);
            Assert.That(shadow.NoLightmaps, Is.False);
            Assert.That(shadow.NoInstancing, Is.True);
            var instanced = settings.ForMaterial(true).ForPass(source, PassType.ForwardBase);
            Assert.That(instanced.NoLightmaps, Is.True);
            Assert.That(instanced.NoInstancing, Is.False);
            Assert.That(new AvatarShaderVariants(false, true).ForPass(source, PassType.ForwardBase).NoLightmaps, Is.False);
            var edited = settings.ForPass(source + "#pragma multi_compile _ LIGHTMAP_ON\n", PassType.ForwardBase);
            Assert.That(edited.NoLightmaps, Is.False);
            Assert.That(edited.NoInstancing, Is.True);
        }

        [TestCase("LIGHTMAP_ON")]
        [TestCase("SHADOWS_SHADOWMASK")]
        [TestCase("LIGHTMAP_SHADOW_MIXING")]
        [TestCase("DIRLIGHTMAP_COMBINED")]
        [TestCase("DYNAMICLIGHTMAP_ON")]
        [TestCase("INSTANCING_ON")]
        public void ExplicitAndImportedDeclarationsAreNotTreatedAsEngineShortcuts(string name)
        {
            var settings = new AvatarShaderVariants(true, true);
            var pass = settings.ForPass(Shortcuts, PassType.ForwardBase);
            Assert.That(pass.Excludes(name), Is.True);
            Assert.That(pass.Excludes("STEREO_INSTANCING_ON"), Is.False);
            Assert.That(pass.Excludes("SHADOWS_SCREEN"), Is.False);
            foreach (string appendix in new[] { "#pragma multi_compile _ " + name,
                "#if MY_FLAG\n#pragma shader_feature_local_vertex " + name + "\n#endif",
                "#include_with_pragmas \"foo.hlsl\"" })
                Assert.That(settings.ForPass(Shortcuts + appendix + "\n", PassType.ForwardBase).Excludes(name), Is.False, appendix);
        }

        [Test]
        public void WindowsStereoInventoryIncludesThePreStrippingPair()
        {
            var keys = new[] { "UNITY_SINGLE_PASS_STEREO", "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "STEREO_CUBEMAP_RENDER_ON" };
            string[] Modes(params string[] names) => SharedShaderConstantSource.StereoAlternatives(names)
                .Select(list => string.Join("+", list)).ToArray();
            Assert.That(Modes(keys), Is.EquivalentTo(keys.Concat(new[] { "", "STEREO_INSTANCING_ON+UNITY_SINGLE_PASS_STEREO" })));
            Assert.That(Modes(keys[1]), Is.EquivalentTo(new[] { "", keys[1] }));
            Assert.That(Modes(), Is.EqualTo(new[] { "" }));
        }

        [Test]
        public void NativeProjectionRetainsRepeatedPassesAndIndependentKeywords()
        {
            var variants = new NativeShaderVariants(new[] { new[] { "X" }, new[] { "Y" }, new[] { "X", "Y" }, new[] { "Z" } },
                new[] { (int)PassType.ForwardBase, (int)PassType.ForwardBase, (int)PassType.ForwardAdd, (int)PassType.Meta });
            string[] Project(string tag, params string[] keys) => variants.Project(NativeShaderVariants.LightMode(tag), keys, 64)
                .Select(row => string.Join("+", row)).ToArray();
            Assert.That(Project("forwardBASE", "X", "Y", "A"), Is.EquivalentTo(new[] { "X", "Y", "A+X", "A+Y" }));
            Assert.That(Project("ForwardAdd", "X", "Y"), Is.EqualTo(new[] { "X+Y" }));
            foreach (string fallback in new[] { "", "Unrecognized", "ShadowCaster", "ForwardBase" })
                Assert.That(Project(fallback, "X", "Y", "Z"), Is.EquivalentTo(new[] { "X", "Y", "X+Y", "Z" }));
            Assert.Throws<InvalidOperationException>(() => variants.Project(PassType.ForwardBase, new[] { "X", "Y", "A" }, 3));
        }
    }
}
