using System;
using System.Linq;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        [TestCase("Name \"CHANGED\"")]
        [TestCase("Name \"BASE\" Tags { \"LightMode\"=\"ForwardBase\" }")]
        public void RowPreflightRejectsChangedPassIdentityBeforeCheckingVariants(string replacement)
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Requires D3D11.");
            var shader = Fixture();
            var original = new MaterialProgramSource(shader);
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            b.SetFloat("_Power", 0.25f);
            var contract = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(contract.TryAppend(b, out var reason), Is.True, reason);
            using var rows = new MaterialRowBindings(contract, MaterialMergeStrategy.MinimizeMaterialSlots);
            string source = MaterialRowShader.Generate(original, contract, rows, default);
            string changed = source.Replace("Name \"BASE\"", replacement);
            Assert.AreNotEqual(source, changed);
            var error = Assert.Throws<InvalidOperationException>(() =>
                SharedShaderConstantSource.ImportRows(shader, changed, new ShaderPropertyUsage(), target));
            StringAssert.Contains("pass identity changed", error.Message);
        }

        [Test]
        public void ShaderStageCacheReusesUnchangedPassAndRechecksChangedPass()
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) || !ContentFactCache.Enabled ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Requires D3D11.");

            string block = Source.Substring(Source.IndexOf(" Pass {", StringComparison.Ordinal));
            block = block.Substring(0, block.IndexOf("ENDHLSL", StringComparison.Ordinal)) + "ENDHLSL\n }";
            var shader = Fixture(Source.Replace("SubShader {", "SubShader {\n" + block.Replace("\"BASE\"", "\"FIRST\"")));
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            b.SetFloat("_Power", 0.125f);
            var contract = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(contract.TryAppend(b, out var reason), Is.True, reason);
            using var rows = new MaterialRowBindings(contract, MaterialMergeStrategy.MinimizeMaterialSlots);
            string source = MaterialRowShader.Generate(new MaterialProgramSource(shader), contract, rows, default);
            long Counter(bool hits) => ContentFactCache.Shared.Snapshot().TryGetValue(MaterialStageValidation.Kind, out var stats)
                ? hits ? stats.Hits : stats.Writes : 0;
            long writes = Counter(false);
            Own(SharedShaderConstantSource.ImportRows(shader, source, new ShaderPropertyUsage(), target));
            Assert.That(Counter(false) - writes, Is.EqualTo(4));
            long read = Counter(true);
            writes = Counter(false);
            int last = source.LastIndexOf("ENDHLSL", StringComparison.Ordinal);
            Assert.That(last, Is.Positive);
            string modified = source.Insert(last, "static const float QA_SECOND_PASS_CONSTANT = 0.5;\n");
            Own(SharedShaderConstantSource.ImportRows(shader, modified, new ShaderPropertyUsage(), target));
            Assert.That(Counter(true) - read, Is.EqualTo(2));
            Assert.That(Counter(false) - writes, Is.EqualTo(2));
        }

        [Test]
        public void ShaderStageCacheInvalidatesContractDependenciesInputsAndTier()
        {
            var cache = ContentFactCache.Shared;
            string context = Guid.NewGuid().ToString("N");
            string Key(string feature = "", GraphicsTier tier = GraphicsTier.Tier2, string contract = "a",
                string dependencies = "bytes", string before = "original", string after = "generated",
                string passLayout = "render state", int pass = 0, ShaderType stage = ShaderType.Vertex) =>
                MaterialStageValidation.Key(cache, context + dependencies, contract, 0, pass, stage,
                    BuildTarget.StandaloneWindows64, before, after, passLayout, "v", "f",
                    new[] { new[] { feature } }, new[] { tier });
            Assert.That(new[] { Key(), Key("ACTIVE"), Key(tier: GraphicsTier.Tier1), Key(contract: "b"),
                Key(dependencies: "optional package"), Key(before: "different original"), Key(after: "different output"),
                Key(passLayout: "lighting"), Key(pass: 1), Key(stage: ShaderType.Fragment) }.Distinct().Count(), Is.EqualTo(10));
            Assert.That(Key(before: ""), Is.Null);
            Assert.That(Key(passLayout: null), Is.Null);
            const string shader = "Shader \"Example\" { SubShader { HLSLINCLUDE\nfloat a;\nENDHLSL\n" +
                "Pass { Cull Back HLSLPROGRAM\nvoid foo(){}\nENDHLSL\n} } }";
            string original = MaterialStageValidation.SharedLayout(shader);
            Assert.That(original, Is.Not.Null);
            Assert.That(MaterialStageValidation.SharedLayout(shader.Replace("foo", "bar")), Is.EqualTo(original));
            Assert.That(MaterialStageValidation.SharedLayout(shader.Replace("float a", "float b")), Is.Not.EqualTo(original));
            Assert.That(MaterialStageValidation.SharedLayout(shader.Replace("Cull Back", "Cull Off")), Is.Not.EqualTo(original));
        }

        [Test]
        public void ShaderStageCacheReplaysProbeAndCrossStageBudgetBeforeAuthorizingUse()
        {
            var cache = ContentFactCache.Shared;
            var key = cache.Key(MaterialStageValidation.Kind, Guid.NewGuid().ToString("N"));
            const GraphicsTier level = GraphicsTier.Tier2;
            var levels = new[] { level };
            var cert = MaterialStageValidation.Open(cache, key, levels);
            cert.Record(level, 1, new[] { "a" }, true);
            cert.Record(level, 48, new[] { "a", "b" }, false);
            cert.Record(level, 2, new[] { "b", "c" }, false);
            cert.Record(level, 49, new[] { "b", "d" }, false);
            cert.MarkRead();
            Assert.That(MaterialStageValidation.Open(cache, key, levels).Cached, Is.False);
            cert.Commit();
            var loaded = MaterialStageValidation.Open(cache, key, levels);
            Assert.That(loaded.Cached && loaded.HasRead, Is.True);
            var budget = new MaterialTextureBudget();
            loaded.Replay(budget, 0, 1, ShaderType.Fragment, true, null);
            budget.ObserveBindings(0, 1, level, ShaderType.Vertex, 16, new[] { "other stage" }, true);
            var issue = Assert.Throws<MaterialDrawLimitException>(() => loaded.Replay(budget, 0, 1, ShaderType.Fragment, false, null));
            CollectionAssert.AreEquivalent(new[] { "a", "b", "c", "d", "other stage" }, issue.ActiveBindings);
            Assert.That(MaterialStageValidation.Open(cache, null, levels), Is.Null);
        }
    }
}
