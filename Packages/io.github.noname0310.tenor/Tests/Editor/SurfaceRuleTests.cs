using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed class SurfaceRuleTests
    {
        private static Shader SyntheticShader(params string[] properties)
        {
            string slots = string.Join(" ", properties.Distinct().Select(p => p + " (\"Input\", 2D) = \"white\" {}"));
            return ShaderUtil.CreateShaderAsset("Shader \"Hidden/TENOR/Schema/" + System.Guid.NewGuid().ToString("N") +
                "\" { Properties { " + slots + " } SubShader { Pass {} } }");
        }

        [Test]
        public void DefaultSlotsComeFromTheTemplateAndCanBeRemoved()
        {
            var template = AssetDatabase.LoadAssetAtPath<GameObject>(TENORTextureOptimizer.SettingsTemplatePath);
            var entries = template.GetComponentsInChildren<TENORTextureOptimizer>(true);
            Assert.That(entries.Length, Is.EqualTo(2));
            var defaults = entries[0].TextureRuleSets;
            Assert.That(defaults.Select(p => p.name), Is.EqualTo(new[] { "Poiyomi", "lilToon" }));
            Assert.That(entries[1].TextureRuleSets, Is.EqualTo(defaults));
            var go = new GameObject("Independent optimizer");
            try
            {
                var setting = go.AddComponent<TENORTextureOptimizer>();
                Assert.That(setting.TextureRuleSets, Is.EqualTo(defaults));
                setting.TextureRuleSets.Clear();
                Assert.That(defaults.Count, Is.EqualTo(2));
                Assert.That(new SurfaceRuleBook(setting.TextureRuleSets).Match(null, "_MainTex", "surface"),
                    Is.EqualTo(SurfaceHint.None));
            }
            finally { Object.DestroyImmediate(go); }
        }

        [TestCase("Poiyomi", "_Matcap2", "_Matcap3NormalMap", "_Matcap2Mask", "_TextGlyphs")]
        [TestCase("lilToon", "_MatCap2ndTex", "_MatCap2ndBumpMap", "_ShadowStrengthMask", "_OutlineVectorTex")]
        public void PresetIsScopedByDeclaredProperties(string preset, string color, string normal, string mask, string data)
        {
            var asset = AssetDatabase.LoadAssetAtPath<TENORTextureRules>(
                "Packages/io.github.noname0310.tenor/Presets/" + preset + ".asset");
            Assert.That(asset.RequiredProperties.Count, Is.GreaterThan(1));
            Assert.That(asset.Rules.All(r => !string.IsNullOrWhiteSpace(r.Pattern)), Is.True);
            Assert.That(asset.Rules.Select(r => (r.Match, r.Pattern)).Distinct().Count(), Is.EqualTo(asset.Rules.Count));
            var slots = new[] { color, normal, mask, data, "_CustomSurface" };
            var included = SyntheticShader(asset.RequiredProperties.Concat(slots).ToArray());
            var partial = SyntheticShader(asset.RequiredProperties.Take(asset.RequiredProperties.Count - 1).Concat(slots).ToArray());
            try
            {
                var rules = new SurfaceRuleBook(new[] { asset });
                Assert.That(rules.Match(partial, color, ""), Is.EqualTo(SurfaceHint.None));
                Assert.That(rules.Match(included, color, ""), Is.EqualTo(SurfaceHint.Color));
                Assert.That(rules.Match(included, normal, ""), Is.EqualTo(SurfaceHint.Normal));
                Assert.That(rules.Match(included, mask, ""), Is.EqualTo(SurfaceHint.Mask));
                Assert.That(rules.Match(included, data, ""), Is.EqualTo(SurfaceHint.Preserve));
                Assert.That(rules.Match(included, "_CustomSurface", ""), Is.EqualTo(SurfaceHint.None));
                Assert.That(rules.Match(partial, normal, ""), Is.EqualTo(SurfaceHint.None));
                Assert.That(new SurfaceRuleBook().Match(included, color, ""), Is.EqualTo(SurfaceHint.None));
            }
            finally
            {
                Object.DestroyImmediate(included);
                Object.DestroyImmediate(partial);
            }
        }

        [TestCase("Poiyomi")]
        [TestCase("lilToon")]
        public void EveryBundledMeshMappingHasAnExplicitRoleAndSignature(string presetName)
        {
            var asset = AssetDatabase.LoadAssetAtPath<TENORTextureRules>(
                "Packages/io.github.noname0310.tenor/Presets/" + presetName + ".asset");
            var properties = asset.UV0Groups.SelectMany(g => g.Slots);
            var shader = SyntheticShader(asset.RequiredProperties.Concat(properties).ToArray());
            try
            {
                var rules = new SurfaceRuleBook(new[] { asset });
                Assert.That(asset.RequiredProperties.Count, Is.GreaterThan(0));
                Assert.That(asset.UV0Groups.Count, Is.GreaterThan(0));
                foreach (var group in asset.UV0Groups)
                foreach (var slot in group.Slots)
                {
                    Assert.That(rules.TryGetProjection(shader, slot, "woven", out var mapping), Is.True, slot);
                    Assert.That(mapping.RequireZero, Is.EquivalentTo(group.RequireZero), slot);
                    Assert.That(mapping.Tiling, Is.EqualTo(group.SharedTiling ?? ""), slot);
                }
            }
            finally { Object.DestroyImmediate(shader); }
        }

        [TestCase("Poiyomi")]
        [TestCase("lilToon")]
        public void OnlyExactSignedNormalRulesCanDeclareStrength(string name)
        {
            var preset = AssetDatabase.LoadAssetAtPath<TENORTextureRules>(
                "Packages/io.github.noname0310.tenor/Presets/" + name + ".asset");
            var shader = SyntheticShader(preset.RequiredProperties.Concat(new[] { "_BumpMap" }).ToArray());
            var extra = ScriptableObject.CreateInstance<TENORTextureRules>();
            try
            {
                bool Resolves(params TENORTextureRules[] sources) =>
                    new SurfaceRuleBook(sources).TryGetNormalScale(shader,"_BumpMap","woven",out var scale) &&
                    scale == "_BumpScale";
                Assert.That(Resolves(preset),Is.True);
                var rule = new TextureInputRule(TextureRuleMatch.PropertyName,"_BumpMap",TextureRuleAction.Normal)
                    { NormalScale = "_BumpScale" };
                extra.Rules.Add(rule);
                Assert.That(Resolves(extra),Is.False);
                extra.RequiredProperties.Add("_BumpMap");
                Assert.That(Resolves(preset,extra),Is.True);
                rule.NormalScale = "_Alternate";
                extra.Rules[0] = rule;
                Assert.That(Resolves(extra,preset),Is.False);
                rule.NormalScale = "";
                extra.Rules[0] = rule;
                Assert.That(Resolves(preset,extra),Is.False);
                rule.Match = TextureRuleMatch.PropertyWords;
                rule.Pattern = "bump";
                rule.NormalScale = "_BumpScale";
                extra.Rules[0] = rule;
                Assert.That(Resolves(extra),Is.False);
                Assert.That(Resolves(extra,preset),Is.False);
                var book = new SurfaceRuleBook(new[] { preset });
                Assert.That(book.TryGetNormalScale(shader,"_BumpMap","body_VAT",out _),Is.False);
            }
            finally
            {
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(extra);
            }
        }

        [TestCase(.25f,.25f,.25f)]
        [TestCase(-.5f,.5f,.5f)]
        [TestCase(.25f,.5f,1f)]
        [TestCase(2f,2f,1f)]
        [TestCase(float.NaN,0f,1f)]
        public void NormalAttenuationNeedsConsensus(float first, float second, float expected)
        {
            NormalScaleConsensus strength = default;
            Assert.That(strength.Scale,Is.EqualTo(1));
            strength.Add(first);
            strength.Add(second);
            strength.Add(second);
            Assert.That(strength.Scale,Is.EqualTo(expected));
        }

        [Test]
        public void MeshHintsNeedAConsistentLocalRoleAndCannotOverrideVetoes()
        {
            var first = ScriptableObject.CreateInstance<TENORTextureRules>();
            var second = ScriptableObject.CreateInstance<TENORTextureRules>();
            var shader = SyntheticShader("_Family", "_Q7", "_Q8");
            try
            {
                const string slot = "_Q7";
                var mapping = new TextureUV0Group { Slots = { slot }, RequireZero = { "_Planar", "_UV" } };
                first.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, slot, TextureRuleAction.Color));
                first.UV0Groups.Add(mapping);
                bool Allows(params TENORTextureRules[] sets) =>
                    new SurfaceRuleBook(sets).TryGetProjection(shader, slot, "woven", out _);
                Assert.That(Allows(first), Is.False, "A global name rule has no UV contract");
                first.RequiredProperties.Add("_Family");
                var frozen = new SurfaceRuleBook(new[] { first });
                Assert.That(Allows(first), Is.True);

                second.RequiredProperties.Add("_Family");
                second.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Q8", TextureRuleAction.Color));
                second.UV0Groups.Add(new TextureUV0Group { Slots = { slot }, RequireZero = { "_UV", "_Planar" } });
                Assert.That(Allows(first, second), Is.False, "Mismatched slot");
                second.Rules.Add(first.Rules[0]);
                Assert.That(Allows(second, first), Is.True, "The order of guards does not matter");
                second.UV0Groups[0].SharedTiling = "_Q8";
                Assert.That(Allows(first, second), Is.False);
                Assert.That(Allows(second, first), Is.False);
                second.RequiredProperties.Add("_Absent");
                Assert.That(Allows(second, first), Is.True, "A different family cannot interfere");

                first.Rules.Add(new TextureInputRule(TextureRuleMatch.TextureWords, "woven", TextureRuleAction.Preserve));
                Assert.That(Allows(first), Is.False);
                first.Rules.RemoveAt(1);
                mapping.RequireZero.Add("");
                Assert.That(Allows(first), Is.False);
                Assert.That(frozen.TryGetProjection(shader, slot, "woven", out var result), Is.True);
                Assert.That(result.RequireZero, Is.EquivalentTo(new[] { "_Planar", "_UV" }));
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
                Object.DestroyImmediate(shader);
            }
        }

        [Test]
        public void ShaderPresetSeparatesMatcapWeightsFromThresholdMasks()
        {
            var asset = AssetDatabase.LoadAssetAtPath<TENORTextureRules>(
                "Packages/io.github.noname0310.tenor/Presets/lilToon.asset");
            var shader = SyntheticShader(asset.RequiredProperties.Concat(
                new[] { "_MatCapBlendMask", "_MatCap2ndBlendMask", "_AlphaMask" }).ToArray());
            try
            {
                var rules = new SurfaceRuleBook(new[] { asset });
                Assert.That(rules.Match(shader, "_MatCapBlendMask", ""), Is.EqualTo(SurfaceHint.BlendWeight));
                Assert.That(rules.Match(shader, "_MatCap2ndBlendMask", ""), Is.EqualTo(SurfaceHint.BlendWeight));
                Assert.That(rules.Match(shader, "_AlphaMask", ""), Is.EqualTo(SurfaceHint.Mask));
            }
            finally { Object.DestroyImmediate(shader); }
        }

        [Test]
        public void AuthoringPickerSeparatesSignatureAndTextureProperties()
        {
            var preset = ScriptableObject.CreateInstance<TENORTextureRules>();
            var shader = ShaderUtil.CreateShaderAsset(@"Shader ""Hidden/TENOR/Picker"" {
                Properties {
                    _Family (""Version"", Float) = 1
                    _Cloud (""Image"", 2D) = ""white"" {}
                    _Sky (""Other"", Cube) = """" {}
                } SubShader { Pass {} }
            }");
            try
            {
                Assert.That(TENORTextureRulesEditor.Available(preset, shader, true), Does.Contain("_Family"));
                Assert.That(TENORTextureRulesEditor.Available(preset, shader, false), Is.EqualTo(new[] { "_Cloud" }));
                TENORTextureRulesEditor.Append(preset, true, "_Family");
                TENORTextureRulesEditor.Append(preset, false, "_Cloud");
                Assert.That(TENORTextureRulesEditor.Available(preset, shader, true), Does.Not.Contain("_Family"));
                Assert.That(TENORTextureRulesEditor.Available(preset, shader, false), Is.Empty);
                Assert.That(preset.Rules.Single().Action, Is.EqualTo(TextureRuleAction.Preserve));
                Assert.That(new SurfaceRuleBook(new[] { preset }).Match(shader, "_Cloud", ""), Is.EqualTo(SurfaceHint.Preserve));
                Assert.That(EditorUtility.CollectDependencies(new Object[] { preset }), Has.No.Member(shader));
            }
            finally
            {
                Undo.ClearUndo(preset);
                Object.DestroyImmediate(preset);
                Object.DestroyImmediate(shader);
            }
        }

        [Test]
        public void ThirdPartyPresetsMayOverlapWithoutOverridingOtherRules()
        {
            var shader = SyntheticShader("_Family", "_Q7");
            var a = ScriptableObject.CreateInstance<TENORTextureRules>();
            var b = ScriptableObject.CreateInstance<TENORTextureRules>();
            try
            {
                a.RequiredProperties.Add("_Family");
                b.RequiredProperties.Add("_Family");
                a.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Q7", TextureRuleAction.Color));
                b.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Q7", TextureRuleAction.Mask));
                var original = new SurfaceRuleBook(new[] { a, b });
                b.RequiredProperties.Add(" ");
                Assert.That(new SurfaceRuleBook(new[] { a, b }).Match(shader, "_Q7", ""), Is.EqualTo(SurfaceHint.Color));
                b.RequiredProperties.Clear();
                b.Rules.Clear();
                b.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Q7", TextureRuleAction.Preserve));
                Assert.That(original.Match(shader, "_Q7", ""), Is.EqualTo(SurfaceHint.Color | SurfaceHint.Mask));
                Assert.That(new SurfaceRuleBook(new[] { b, a }).Match(shader, "_Q7", ""),
                    Is.EqualTo(SurfaceHint.Preserve | SurfaceHint.Color));
            }
            finally
            {
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
                Object.DestroyImmediate(shader);
            }
        }

        [TestCase("_FabricMain3rdTex", SurfaceHint.Color)]
        [TestCase("_matcapMap", SurfaceHint.Color)]
        [TestCase("_MatCap2ndTex", SurfaceHint.Color)]
        [TestCase("_MatCap2ndBlendMask", SurfaceHint.Mask)]
        [TestCase("_ClearCoatBump2ndMap", SurfaceHint.Normal)]
        [TestCase("_Bump2ndScaleMask", SurfaceHint.Mask)]
        [TestCase("_MyNormalVariance", SurfaceHint.None)]
        [TestCase("_Colorful", SurfaceHint.None)]
        [TestCase("_private", SurfaceHint.None)]
        [TestCase("_abnormal", SurfaceHint.None)]
        public void UserDefinedEndingMatchesWholeWords(string name, SurfaceHint expected)
        {
            var asset = ScriptableObject.CreateInstance<TENORTextureRules>();
            try
            {
                foreach (var term in new[] { "main", "mat cap", "color" })
                    asset.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, term, TextureRuleAction.Color));
                foreach (var term in new[] { "bump", "normal" })
                    asset.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, term, TextureRuleAction.Normal));
                asset.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "mask", TextureRuleAction.Mask));
                var rules = new SurfaceRuleBook(new[] { asset });
                Assert.That(rules.Match(null, name, "some image"), Is.EqualTo(expected));
            }
            finally { Object.DestroyImmediate(asset); }
        }

        [TestCase("_CoatVATAlbedo", "color")]
        [TestCase("_HiddenRestPositionTex", "black")]
        [TestCase("_Volume_LUT", "cloth")]
        [TestCase("_NormalMap", "MyMeshBindPose_N")]
        [TestCase("_MainTex", "data 2")]
        [TestCase("_BaseColorTex", "VAT-03")]
        public void DataCanVetoAnOtherwiseRecognizedSurface(string property, string texture)
        {
            var rules = new SurfaceRuleBook();
            Assert.That(rules.Match(null, property, texture) & SurfaceHint.Preserve, Is.EqualTo(SurfaceHint.Preserve));
        }

        [Test]
        public void SourcesAreLocalOrderIndependentAndSnapshotPerBuild()
        {
            var a = ScriptableObject.CreateInstance<TENORTextureRules>();
            var b = ScriptableObject.CreateInstance<TENORTextureRules>();
            try
            {
                a.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName,"_Q7",TextureRuleAction.Color));
                b.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyWords, "cloth pattern", TextureRuleAction.Mask));
                b.Rules.Add(new TextureInputRule(TextureRuleMatch.TextureWords, "do not touch", TextureRuleAction.Preserve));
                b.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "thread weave", TextureRuleAction.Color));
                var rules = new SurfaceRuleBook(new[] { a, null, b, a });
                var other = new SurfaceRuleBook(new[] { b, a });
                a.Rules.Clear();
                Assert.That(rules.Match(null, "_Q7",null), Is.EqualTo(SurfaceHint.Color));
                Assert.That(rules.Match(null, "_q7",null), Is.EqualTo(SurfaceHint.None));
                Assert.That(rules.Match(null, "_Q7","do_not_touch 02"),Is.EqualTo(SurfaceHint.Color | SurfaceHint.Preserve));
                Assert.That(rules.Match(null, "_MyClothPatternLookup2","test"), Is.EqualTo(SurfaceHint.Preserve | SurfaceHint.Mask));
                Assert.That(rules.Match(null, "_CoatThreadWeave3rdTex","test"),Is.EqualTo(SurfaceHint.Color));
                Assert.That(rules.Match(null, "_Q7","DoNotTouch"),Is.EqualTo(other.Match(null, "_Q7","DoNotTouch")));
                Assert.That(new SurfaceRuleBook(new[] { a }).Match(null, "_Q7","test"), Is.EqualTo(SurfaceHint.None));
            }
            finally
            {
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
            }
        }

        [Test]
        public void EveryUnresolvedReaderNeedsEvidence()
        {
            SurfaceRequirements needed = default;
            var color = new SurfaceProfile(SurfaceRole.Color,true);
            Assert.That(needed.Confirm(ref color, true), Is.False);
            needed.Add(SurfaceHint.Color,false,false);
            Assert.That(needed.Confirm(ref color, true), Is.True);
            Assert.That(needed.Confirm(ref color, false), Is.False);
            needed.Add(SurfaceHint.None,false,false);
            Assert.That(needed.Confirm(ref color, true), Is.False);

            needed = default;
            needed.Add(SurfaceHint.None, false, true);
            Assert.That(needed.Confirm(ref color, true), Is.True);
            needed.Add(SurfaceHint.Mask,false,false);
            Assert.That(needed.Confirm(ref color, true), Is.True);
            Assert.That(color.InspectLinear, Is.True);
            Assert.That(color.Role, Is.EqualTo(SurfaceRole.Unknown));
        }

        [TestCase(SurfaceHint.Color | SurfaceHint.Mask)]
        [TestCase(SurfaceHint.Preserve | SurfaceHint.Normal)]
        [TestCase(SurfaceHint.Normal)]
        [TestCase(SurfaceHint.None)]
        public void AWeakHintCannotAssignAnIncompatibleStorageRole(SurfaceHint hint)
        {
            var color = new SurfaceProfile(SurfaceRole.Color, true);
            SurfaceRequirements needed = default;
            needed.Add(hint,false,false);
            Assert.That(needed.Confirm(ref color, true), Is.False);
            var normal = new SurfaceProfile(SurfaceRole.Normal, false);
            needed = default;
            needed.Add(SurfaceHint.None,true,false);
            Assert.That(needed.Confirm(ref normal,false), Is.True);
            Assert.That(needed.Confirm(ref normal,true), Is.False);
            needed.Add(SurfaceHint.Mask,false,false);
            Assert.That(needed.Confirm(ref normal,false), Is.False);
        }
    }
}
