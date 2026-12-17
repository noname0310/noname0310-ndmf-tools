using System;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class AtlasLifecycleTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void TextureNameRulesSurviveEarlierStorageSharing(bool protectedFirst)
        {
            var storage = root.AddComponent<ALTOTraceAndOptimizeMaterials>();
            storage.OptimizeTextureStorage = true;
            storage.ShareEquivalentMaterials = false;
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.OptimizeTextures = false;
            settings.ShareTextures = true;
            settings.PackMaterialTextures = false;
            var rules = ScriptableObject.CreateInstance<TENORTextureRules>();
            rules.RequiredProperties.Add("_MainTex");
            rules.Rules.Add(new TextureInputRule(TextureRuleMatch.TextureWords, "Chiffon", TextureRuleAction.Preserve));
            AssetDatabase.CreateAsset(rules, sourceFolder + "/ThirdParty.asset");
            settings.TextureRuleSets.Add(rules);

            // The image payload and sampler settings are identical. A change
            // of name before encoding would erase or transfer the exclusion.
            MeshRenderer special = null;
            if (protectedFirst) special = Surface("Chiffon", Color.magenta);
            var a = Surface("Woven", Color.magenta);
            var b = Surface("Cotton", Color.magenta);
            if (!protectedFirst) special = Surface("Chiffon", Color.magenta);
            var protectedSource = special.sharedMaterial.mainTexture;
            Assert.That(protectedSource.name, Does.Contain("Chiffon"));
            Assert.That(a.sharedMaterial.mainTexture, Is.Not.SameAs(b.sharedMaterial.mainTexture));
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);

            Assert.That(a.sharedMaterial.mainTexture, Is.SameAs(b.sharedMaterial.mainTexture));
            Assert.That(special.sharedMaterial.mainTexture, Is.SameAs(protectedSource));
            Assert.That(a.sharedMaterial.mainTexture, Is.Not.SameAs(protectedSource));
        }

        // The generated shader has no editable asset path. The direct program
        // is available, but we cannot prove the entire sampling contract.
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void InferredResizeRequiresEvidenceForEveryRead(bool strict, bool exclude)
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("Requires a compute-capable editor.");
            var settings = root.AddComponent<TENORTextureOptimizer>();
            Assert.That(settings.StrictTextureSampling, Is.False);
            settings.StrictTextureSampling = strict;
            settings.ShareTextures = false;
            settings.PackMaterialTextures = false;
            const string code = @"Shader ""Hidden/Generated/CODE"" {
                Properties { [MainTexture] TEX (""Image"",2D)=""white"" {} }
                SubShader { Pass { HLSLPROGRAM
                #pragma target 4.5
                #pragma vertex vert
                #pragma fragment frag
                Texture2D<float4> TEX;
                SamplerState samplerTEX;
                float4 vert(float4 p : POSITION) : SV_POSITION {return p;}
                float4 frag(float4 p : SV_POSITION) : SV_Target {return FETCH;}
                ENDHLSL
                } }
            }";
            string random = "_" + Guid.NewGuid().ToString("N");
            var hints = ScriptableObject.CreateInstance<TENORTextureRules>();
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Q7", TextureRuleAction.Color));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_Blocked", TextureRuleAction.Preserve));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, "_TestColor", TextureRuleAction.Mask));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "base color", TextureRuleAction.Color));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "color", TextureRuleAction.Color));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "diffuse", TextureRuleAction.Color));
            hints.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyEnding, "albedo", TextureRuleAction.Color));
            AssetDatabase.CreateAsset(hints, sourceFolder+"/LocalRules.asset");
            settings.TextureRuleSets.Add(hints);

            // No reference to the authoring shader, importer or built-in
            // presets is needed for a separately distributed shader family.
            var shared = ScriptableObject.CreateInstance<TENORTextureRules>();
            shared.RequiredProperties.Add("_FamilyVersion");
            shared.RequiredProperties.Add("_Feature");
            foreach (string slot in new[] { "_LayerOne", "_LayerTwo", "_LayerThree" })
                shared.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, slot, TextureRuleAction.Color));
            AssetDatabase.CreateAsset(shared, sourceFolder + "/ThirdParty.asset");
            settings.TextureRuleSets.Add(shared);
            string[] arbitrary =
            {
                "_Sample", random, random+"B", random+"C", random+"D", random+"E",
                random+"Unclassified", "_ThreadBaseColorMap", "_CoatVATColor", "_Q7",
                "_Blocked", "_TestColor", "_PatternDiffuse", "_TexelAlbedo",
                "_LayerOne", "_LayerTwo", "_LayerThree"
            };
            var rows = arbitrary.Select((name,i) =>
            {
                var renderer = Surface("item" + i, Color.white, 512);
                var image = (Texture2D)renderer.sharedMaterial.mainTexture;
                using (var data = new SerializedObject(image))
                {
                    data.FindProperty("m_StreamingMipmaps").boolValue = true;
                    data.ApplyModifiedPropertiesWithoutUndo();
                }
                if (i == 3) image.filterMode = FilterMode.Point;
                string fetch = i switch
                {
                    2 or 13 => "TEX.Load(int3(p.xy,0))",
                    5 => "TEX.Sample(samplerTEX, p.xy*.002, int2(0,1))",
                    _ => "TEX.Sample(samplerTEX, p.xy*.002)"
                };
                // Matching control-flow syntax in both stages cannot
                // turn a fragment-only read into a geometry input.
                string input = i == 1
                    ? code.Replace("return p;", "if (p.x < 0) { p.x *= 2; } return p;")
                        .Replace("return FETCH;", "if (p.x < 1) { return FETCH; } return 0;")
                    : code;
                // A shared image drives vertex displacement and color. The
                // fragment read alone would allow an inferred downsize.
                if (i == 4)
                    input = input.Replace("return p;", "p.x += TEX.SampleGrad(samplerTEX, p.xy, float2(.01,0), float2(0,.01)).r; return p;");
                if (i >= 6 && i != 10)
                    input = input.Replace("[MainTexture] ", "");
                if (i >= 14)
                {
                    string signature = "_FamilyVersion (\"Version\",Float)=1 ";
                    if (i != 15) signature += "_Feature (\"Feature\",Float)=1 ";
                    input = input.Replace("Properties {", "Properties { " + signature);
                }
                if (i == 12 || i == 16)
                {
                    // A second consumer has no established role.
                    input = input.Replace("Properties {", "Properties { _ExtraSlot (\"Unknown\",2D)=\"white\" {} ")
                        .Replace("Texture2D<float4> TEX;", "Texture2D<float4> TEX, _ExtraSlot;")
                        .Replace("return FETCH;", "return FETCH + _ExtraSlot.Sample(samplerTEX,p.xy*.002);");
                }
                if (i == 16) input = input.Replace("_ExtraSlot", "_Blocked");
                string text = input.Replace("CODE", Guid.NewGuid().ToString("N")).Replace("FETCH",fetch).Replace("TEX", name);
                var shader = ShaderUtil.CreateShaderAsset(text, true);
                Assert.That(ShaderUtil.ShaderHasError(shader), Is.False,
                    string.Join("\n",ShaderUtil.GetShaderMessages(shader).Select(m => m.message)));
                AssetDatabase.CreateAsset(shader,sourceFolder + "/" + name + ".asset");
                var material = new Material(shader);
                material.SetTexture(name,image);
                if (i == 12) material.SetTexture("_ExtraSlot",image);
                if (i == 16) material.SetTexture("_Blocked",image);
                AssetDatabase.CreateAsset(material,sourceFolder + "/" + name + ".mat");
                renderer.sharedMaterial = material;
                if (exclude) settings.PreserveTextures.Add(image);
                return (renderer, image, name);
            }).ToArray();
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            for (int i = 0; i < rows.Length; i++)
            {
                var (renderer,image,name) = rows[i];
                var actual = (Texture2D) renderer.sharedMaterial.GetTexture(name);
                Assert.That(image.width, Is.EqualTo(512));
                var persisted = AssetDatabase.LoadAssetAtPath<Material>(sourceFolder + "/" + name + ".mat");
                Assert.That(AssetDatabase.GetAssetPath(persisted.GetTexture(name)),
                    Is.EqualTo(AssetDatabase.GetAssetPath(image)),name);
                if (strict || exclude || !(i == 0 || i == 1 || i == 7 || i == 9 || i == 14))
                {
                    Assert.That(actual.width, Is.EqualTo(image.width),name);
                    Assert.That(actual.imageContentsHash, Is.EqualTo(image.imageContentsHash),name);
                }
                else
                {
                    Assert.That(actual.width, Is.LessThan(512),name);
                    if (i == 1)
                        Assert.That(actual.width, Is.EqualTo(rows[0].renderer.sharedMaterial.mainTexture.width));
                    Assert.That(actual.width, Is.GreaterThanOrEqualTo(128), name);
                    Assert.That(actual.graphicsFormat, Is.EqualTo(image.graphicsFormat));
                    Assert.That(actual.streamingMipmaps, Is.True);
                    Assert.That(actual.mipmapCount, Is.EqualTo(1 + Mathf.RoundToInt(Mathf.Log(actual.width, 2))), name);
                }
            }
        }
    }
}
