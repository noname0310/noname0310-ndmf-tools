using System;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public class AvatarShaderVariantsTests
    {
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
