using System.Collections.Generic;
using System.IO;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Meshes;
using System.Text;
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
        [Test]
        public void TooManyLiveTextureBindingsSplitIntoSmallerValidatedDraws()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Requires Direct3D 11.");
            var root = Own(new GameObject("Split draws"));
            using var registry = new nadena.dev.ndmf.ObjectRegistryScope(new nadena.dev.ndmf.ObjectRegistry(root.transform));
            var renderer = root.AddComponent<MeshRenderer>();
            var mesh = TwoQuads();
            mesh.subMeshCount = 4;
            for (int i = 0; i < 4; i++)
            {
                int start = 4 * (i / 2);
                mesh.SetTriangles(new[] { start, start + 1 + i % 2, start + 2 + i % 2 }, i);
            }
            root.AddComponent<MeshFilter>().sharedMesh = mesh;
            // Each individual draw uses 62 textures. Joining all four would
            // need 65, but two adjacent pairs are valid and use 63 each.
            var names = Enumerable.Range(0,61).Select(i => "_Shared" + i).ToArray();
            var source = Source.Replace("    Texture2D _MaskTex;",
                string.Concat(names.Select(n => "    Texture2D " + n + ";\n")) +
                "    SamplerState sampler_Shared0;\n    Texture2D _MaskTex;")
                .Replace("return _Power", "float sum = 0;\n" +
                    string.Concat(names.Select(n => "        sum += " + n + ".Sample(sampler_Shared0,input.uv).g;\n")) +
                    "        return sum * .001 + _Power");
            var shader = Fixture(source);
            var rows = Enumerable.Range(0,4).Select(i =>
            {
                var material = Own(new Material(shader));
                material.SetTexture("_MaskTex", Image(16,9 + i * 21));
                return material;
            }).ToArray();
            renderer.sharedMaterials = rows;
            var diagnostics = new System.Collections.Generic.List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, asset => Own(asset), diagnostics);
            Assert.That(result.Count,Is.EqualTo(2),string.Join("\n",diagnostics));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(2));
            var output = root.GetComponent<MeshFilter>().sharedMesh;
            Assert.That(output.GetIndexCount(0),Is.EqualTo(6));
            Assert.That(output.GetIndexCount(1),Is.EqualTo(6));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TextureCapacityCanShareOnlyImmutableMatchingDefaults(bool mutable)
        {
            var shader = Fixture(Source.Replace("    _Power (", "    _A (\"A\", 2D) = \"white\" {}\n" +
                "    _B (\"B\", 2D) = \"white\" {}\n    _C (\"C\", 2D) = \"black\" {}\n" +
                "    [PerRendererData] _D (\"D\", 2D) = \"white\" {}\n    _Power ("));
            var first = Own(new Material(shader)); var second = Own(new Material(shader));
            second.SetFloat("_Power", 0.7f);
            var writers = new HashSet<string>();
            if (mutable) writers.Add("_B");
            var contract = new MaterialDrawContract(first, new ShaderPropertyUsage(), writers, new VrcFallbackPropertyContract());
            Assert.IsTrue(contract.TryAppend(second, out string issue), issue);
            var visible = new HashSet<string> { "_A", "_B", "_C", "_D" };
            var alternative = contract.WithCommonDefaults(visible);
            if (mutable) Assert.IsNull(alternative);
            else
            {
                Assert.NotNull(alternative);
                CollectionAssert.AreEquivalent(new[] { "_A", "_B" }, alternative.Fields.Where(f => f.Texture).Select(f => f.Name));
                Assert.IsNull(alternative.WithCommonDefaults(visible));
            }
            Assert.IsFalse(contract.Fields.Any(f => f.Texture));
            visible.Remove("_A");
            Assert.IsNull(contract.WithCommonDefaults(visible));
        }

        [Test]
        public void SharingSuggestionKeepsPassAndTierEvidenceSeparate()
        {
            var budget = new MaterialTextureBudget();
            const GraphicsTier t = GraphicsTier.Tier1;
            bool Pair(ISet<string> names) => names.Contains("_WhiteA") && names.Contains("_WhiteB");
            budget.ObserveBindings(0, 0, t, ShaderType.Fragment, 2, new[] { "_WhiteA", "_Black" }, true);
            budget.ObserveBindings(1, 0, t, ShaderType.Fragment, 1, new[] { "_WhiteB" }, true);
            budget.ObserveBindings(0, 1, t, ShaderType.Fragment, 1, new[] { "_WhiteB" }, true);
            budget.ObserveBindings(0, 0, GraphicsTier.Tier2, ShaderType.Fragment, 1, new[] { "_WhiteB" }, true);
            Assert.IsFalse(budget.PreferObservedDefaults(null, Pair));
            budget.ObserveBindings(0, 0, t, ShaderType.Vertex, 1, new[] { "_WhiteB" }, true);
            Assert.IsTrue(budget.PreferObservedDefaults(null, Pair));
            Assert.IsFalse(budget.PreferObservedDefaults(null, null));
            Assert.IsFalse(budget.PreferObservedDefaults(null, _ => false));
        }

        [Test]
        public void CachedProbeCannotApproveAnotherMaterialOrOverrideTheLimit()
        {
            if (!ContentFactCache.Enabled) Assert.Ignore("Requires disk cache.");
            var cache = ContentFactCache.Shared;
            var key = System.Guid.NewGuid().ToString("N");
            var budget = new MaterialTextureBudget(cache, key);
            string[] names = { "_A", "_B" };
            budget.ObserveBindings(0, 0, GraphicsTier.Tier1, ShaderType.Fragment, 2, names, true);
            Assert.IsTrue(budget.PreferObservedDefaults(key, observed => observed.SetEquals(names)));
            Assert.IsTrue(MaterialTextureBudget.PreferCachedDefaults(cache, key, observed => observed.SetEquals(names)));
            Assert.IsFalse(MaterialTextureBudget.PreferCachedDefaults(cache, key, _ => false));
            Assert.IsFalse(MaterialTextureBudget.PreferCachedDefaults(cache, key + "changed", _ => true));
            Assert.IsFalse(MaterialTextureBudget.PreferCachedDefaults(cache, key, null));
            var next = new MaterialTextureBudget(cache, key);
            Assert.Throws<MaterialDrawLimitException>(() => next.Observe(0, 0, GraphicsTier.Tier1, ShaderType.Fragment, 65));
        }

        [Test]
        public void SelectingADifferentLayoutCannotCertifyAnIncompleteShader()
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) || !ContentFactCache.Enabled ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) Assert.Ignore("Requires D3D11.");
            string extra = "_Other" + System.Guid.NewGuid().ToString("N");
            var shader = Fixture(Source.Replace("    Texture2D _MaskTex;", "    Texture2D _MaskTex;\n    Texture2D " + extra + ";")
                .Replace("return _Power", "return " + extra + ".Sample(sampler_MaskTex, input.uv).g + _Power"));
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            b.SetFloat("_Power", 0.125f);
            var contract = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(),
                new VrcFallbackPropertyContract());
            Assert.IsTrue(contract.TryAppend(b, out string issue), issue);
            using var rows = new MaterialRowBindings(contract, MaterialMergeStrategy.MinimizeMaterialSlots);
            string source = MaterialRowShader.Generate(new MaterialProgramSource(shader), contract, rows, default);
            long Writes(string kind) => ContentFactCache.Shared.Snapshot().TryGetValue(kind, out var stats) ? stats.Writes : 0;
            long programs = Writes(AnalysisCacheContracts.MaterialRowValidation);
            long stages = Writes(MaterialStageValidation.Kind);
            int proposals = 0;
            bool Choose(ISet<string> live)
            {
                proposals++;
                return live.Contains("_MaskTex") && live.Contains(extra);
            }
            for (int run = 0; run < 2; ++run)
                Assert.IsNull(SharedShaderConstantSource.ImportRows(shader, source, new ShaderPropertyUsage(), target,
                    preferDefaults: Choose));
            Assert.AreEqual(2, proposals);
            Assert.AreEqual(programs, Writes(AnalysisCacheContracts.MaterialRowValidation));
            Assert.AreEqual(stages, Writes(MaterialStageValidation.Kind));
            Assert.NotNull(Own(SharedShaderConstantSource.ImportRows(shader, source, new ShaderPropertyUsage(), target)));
            Assert.AreEqual(programs + 1, Writes(AnalysisCacheContracts.MaterialRowValidation));
            Assert.Greater(Writes(MaterialStageValidation.Kind), stages);
        }

        [TestCase(8)]
        [TestCase(63)]
        public void LinkedDrawsShareMatchingDefaultsBeforeAndAtTheLimit(int count)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var names = Enumerable.Range(0,count).Select(i => "_Sample" + i + "Mask").ToArray();
            string props = string.Concat(names.Select(n => n + " (\"Image\",2D) = \"white\" {}\n"));
            string extra = "SamplerState sampler_Linear_Clamp;\n" + string.Concat(names.Select(n => "Texture2D " + n + ";\n"));
            // A binary fraction avoids reassociating inexact decimal
            // weights when the compiler sees identical immutable samples.
            string expression = "(SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r" + string.Concat(names.Select(n =>
                " + .0009765625 * SAMPLE(" + n + ", sampler_Linear_Clamp, input.uv).g")) + ")";
            var shader = LinkedShader(expression, extra, properties: props);
            var root = Own(new GameObject("Two surfaces"));
            using var scope = new nadena.dev.ndmf.ObjectRegistryScope(new nadena.dev.ndmf.ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader)); var b = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(16, 77)); b.SetTexture("_MaskTex", Image(16, 59));
            renderer.sharedMaterials = new[] { a, b };
            var pixels = Pixels(mesh, false, a, b);
            var log = new List<string>();
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots, settings, null, o => Own(o), log);
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1), string.Join("\n", log));
            Assert.IsTrue(renderer.sharedMaterial.GetTexturePropertyNames().Any(n => n.StartsWith(MaterialRowBindings.Prefix + "SharedImage")));
            CollectionAssert.AreEqual(pixels, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [Test]
        public void TextureCapacityUsesStagePeaksPerPassSubshaderAndTier()
        {
            var budget = new MaterialTextureBudget();
            const GraphicsTier tier = GraphicsTier.Tier2;
            foreach (int count in new[] { 47, 2, 48, 48 })
                budget.Observe(0,0,tier,ShaderType.Fragment,count);
            budget.Observe(0,0,tier,ShaderType.Vertex,16);
            budget.Observe(0,1,tier,ShaderType.Fragment,64);
            budget.Observe(0,0,GraphicsTier.Tier1,ShaderType.Fragment,64);
            budget.Observe(1,0,tier,ShaderType.Fragment,64);
            Assert.Throws<MaterialDrawLimitException>(() => budget.Observe(0,0,tier,ShaderType.Vertex,17));
            Assert.Throws<MaterialDrawLimitException>(() => budget.Observe(0,0,tier,ShaderType.Fragment,49));
            Assert.Throws<MaterialDrawLimitException>(() => budget.Observe(0,2,tier,ShaderType.Fragment,65));
            Assert.Throws<MaterialDrawLimitException>(() => budget.Observe(0,3,tier,ShaderType.Vertex,17));
        }

        // Native compilation can succeed even though binding the generated
        // program for drawing would be invalid. Never draw the oversized cases.
        [TestCase(82, 1)]
        [TestCase(82, 64)]
        [TestCase(82, 65)]
        [TestCase(1, 68)]
        public void TextureCapacityUsesLiveBindingsInsteadOfPropertyDeclarations(int declarations, int reads)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Windows D3D target.");
            var code = new StringBuilder("Shader \"Hidden/ALTO/DrawTest\" { Properties {\n");
            for (int i = 0; i < declarations; i++) code.Append("_Tex" + i + " (\"Layer\",2D)=\"white\" {}\n");
            code.Append(@"}
SubShader { Pass {
    HLSLPROGRAM
    #pragma target 5.0
    #pragma vertex vert
    #pragma fragment frag
    float4 vert(float4 vertex : POSITION) : SV_POSITION { return vertex; }
    SamplerState sampler_Tex0;
");
            for (int i = 0; i < Mathf.Max(reads,declarations); i++) code.Append("Texture2D<float4> _Tex" + i + ";\n");
            code.Append("float4 frag(float4 p : SV_POSITION) : SV_Target { float4 c=0;\n");
            for (int i = 0; i < reads; i++) code.Append("c+=_Tex" + i + ".Sample(sampler_Tex0, p.xy);\n");
            code.Append("return c; }\n    ENDHLSL\n} } }");
            var shader = Fixture(code.ToString());
            var pass = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0).GetPass(0);
            var program = pass.CompileVariant(ShaderType.Fragment, new string[0], ShaderCompilerPlatform.D3D,
                BuildTarget.StandaloneWindows64, GraphicsTier.Tier3, false);
            Assert.IsTrue(program.Success);
            Assert.That(program.TextureBindings.Length,Is.EqualTo(reads));
            void Verify() => new MaterialTextureBudget().Observe(0,0,GraphicsTier.Tier3,ShaderType.Fragment,program);
            if (reads <= 64) Assert.DoesNotThrow(Verify);
            else Assert.Throws<MaterialDrawLimitException>(Verify);
            if (reads < 64) return;
            string folder = Path.Combine(Path.GetTempPath(), "ALTO-Layout-" + System.Guid.NewGuid().ToString("N"));
            try
            {
                var cache = new ContentFactCache(folder, "test", AnalysisCacheContracts.Revision);
                var budget = new MaterialTextureBudget(cache, "same program");
                budget.Observe(0, 0, GraphicsTier.Tier3, ShaderType.Vertex, 2);
                budget.Observe(0, 1, GraphicsTier.Tier3, ShaderType.Vertex, 9);
                var first = Assert.Throws<MaterialDrawLimitException>(() =>
                    budget.Observe(0, 0, GraphicsTier.Tier3, ShaderType.Fragment, program));
                var disk = new ContentFactCache(folder, "test", AnalysisCacheContracts.Revision);
                var other = Assert.Throws<MaterialDrawLimitException>(() => new MaterialTextureBudget(disk, "same program"));
                CollectionAssert.AreEquivalent(first.ActiveBindings, other.ActiveBindings);
                Assert.That(other.Message, Is.EqualTo(first.Message));
                Assert.DoesNotThrow(() => new MaterialTextureBudget(disk, "changed program"));
                Assert.DoesNotThrow(() => new MaterialTextureBudget(disk, null));
            }
            finally
            {
                if (Directory.Exists(folder))
                {
                    foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                    Directory.Delete(folder);
                }
            }
        }
    }
}
