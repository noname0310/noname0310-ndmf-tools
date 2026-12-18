using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private static readonly Dictionary<ShaderType, string> InterfaceEntries = new()
        { [ShaderType.Vertex] = "vert", [ShaderType.Fragment] = "frag" };
        private const string InterfaceShader = "struct Input {float4 p:POSITION;};\n" +
            "struct Varying {float4 p:SV_POSITION;uint eye:BLENDINDICES0;};\n" +
            "Varying vert(Input input) {Varying o; o.p=input.p;o.eye=0;return o;}\n" +
            "float4 frag(Varying input):SV_Target{return input.eye;}\n";

        [TestCase("stereo", true)] [TestCase("vertexId", false)] [TestCase("boneIndex", false)]
        [TestCase("primitiveId", false)] [TestCase("missingFragment", false)]
        [TestCase("duplicateStruct", false)] [TestCase("duplicateEntry", false)]
        [TestCase("alias", false)] [TestCase("nul", false)]
        public void CombinedShaderInterfaceSeparatesMeshAttributesFromVaryings(string variation, bool absent)
        {
            string source = InterfaceShader;
            if (variation == "vertexId") source = source.Replace("p:POSITION;", "p:POSITION;uint id:SV_VertexID;");
            if (variation == "boneIndex") source = source.Replace("p:POSITION;", "p:POSITION;uint id:BLENDINDICES0;");
            if (variation == "primitiveId") source = source.Replace("frag(Varying input)", "frag(Varying input,uint id:SV_PrimitiveID)");
            if (variation == "missingFragment") source = source.Replace("frag(", "other(");
            if (variation == "duplicateStruct") source += "struct Input {uint id:SV_VertexID;};";
            if (variation == "duplicateEntry") source += "float4 vert(uint id:SV_VertexID):SV_POSITION{return id;}";
            if (variation == "alias") source = source.Replace("struct Input", "typedef Actual Input;struct Actual");
            if (variation == "nul") source += '\0';
            var slice = ShaderPassInputInterface.Analyze(source, "interface.hlsl", InterfaceEntries, ShaderInputQuery.MeshIndices);
            Assert.That(slice.Complete, Is.EqualTo(absent), slice.Issue);
        }

        private static ShaderInputVariantProof.Result InterfaceVariants(string code, params string[] keywords)
            => InterfaceVariants(code, ShaderInputQuery.MeshIndices, keywords);

        private static ShaderInputVariantProof.Result InterfaceVariants(string code, ShaderInputQuery query, params string[] keywords)
        {
            const string file = "interface.hlsl";
            var entries = query.VertexStreamOnly
                ? new Dictionary<ShaderType, string> { [ShaderType.Vertex] = "vert" }
                : InterfaceEntries;
            ShaderInputUseSlice slice = null;
            return ShaderInputVariantProof.Analyze(query, "vert", enabled =>
            {
                var program = new PpProgram(null); var state = new PpState();
                foreach (string keyword in enabled) state.Macros[keyword] = new PpBinding(new[] { new PpMacro(keyword, PpLexer.Lex("1").ToArray()) });
                var interpreter = new PpInterpreter(program);
                interpreter.Run(program.Parse(new ShaderPreprocessorGraph.Source(file, code)), state);
                string concrete = string.Join("\n", interpreter.Output.Where(t => t.Length != 0)
                    .Select(t => "#line " + t[0].Line + " \"" + file + "\"\n" + PpLexer.Spell(t)));
                slice = ShaderPassInputInterface.Analyze(concrete, file, entries, query);
                return new ShaderInputVariantProof.Sample { Original = concrete, Specialized = concrete,
                    InputLive = slice.Issue == ShaderProgramInspection.InputIssue, Issue = slice.Complete ? null : slice.Issue };
            }, demand => ShaderPreprocessorGraph.AnalyzeDemand(new ShaderPreprocessorGraph.Source(file, code), null, demand, keywords),
                (graph, representative) => ShaderKeywordPlan.Enumerate(keywords, Array.Empty<string[]>(),
                    keywords.Where(representative).ToDictionary(k => k, k => false), new HashSet<string>(), 256), null,
                _ => slice, validateDependencies: ShaderPassInputInterface.ValidateDependencies);
        }

        [TestCase("float4 uv : TEXCOORD0;", true)]
        [TestCase("float4 uv : TEXCOORD7;", false)]
        [TestCase("float4 uv[2] : TEXCOORD6;", false)]
        [TestCase("float4x4 uv : TEXCOORD4;", false)]
        [TestCase("double4 uv : TEXCOORD6;", false)]
        [TestCase("float2 uv : TEXCOORD0;\n#if DETAIL\nfloat4 channel : TEXCOORD7;\n#endif\n", false)]
        [TestCase("\n#if DETAIL\nfloat4x4\n#else\nfloat2\n#endif\nuv : TEXCOORD4;", false)]
        [TestCase("\n#if DETAIL\nfloat2 uv : TEXCOORD2;\n#else\nfloat2 uv : TEXCOORD4;\n#endif\n", true)]
        public void VertexStreamInterfaceCoversEveryConditionalInputDeclaration(string fields, bool safe)
        {
            string source = InterfaceShader.Replace("float4 p:POSITION;", "float4 p:POSITION;\n" + fields + "\n")
                .Replace("BLENDINDICES0", "TEXCOORD7");
            var result = InterfaceVariants(source, ShaderInputQuery.VertexStream("TEXCOORD", 7), "DETAIL");
            Assert.That(result.Complete && !result.InputLive, Is.EqualTo(safe), result.Issue);
        }

        [TestCase("min16float4")] [TestCase("min10float4")] [TestCase("min16int4")]
        [TestCase("min12int4")] [TestCase("min16uint4")] [TestCase("dword4")]
        public void CombinedShaderInterfaceAcceptsMinimumPrecisionNumericFields(string type)
        {
            var slice = ShaderPassInputInterface.Analyze(InterfaceShader.Replace("float4 p:POSITION", type + " p:POSITION"),
                "interface.hlsl", InterfaceEntries, ShaderInputQuery.MeshIndices);
            Assert.That(slice.Complete, Is.True, slice.Issue);
        }

        [Test]
        public void CombinedShaderInterfaceIgnoresIndependentLightingPermutations()
        {
            var keywords = Enumerable.Range(0, 14).Select(i => "LIGHT" + i).ToArray();
            string code = InterfaceShader.Replace("return input.eye;", "\n" +
                string.Concat(keywords.Select(k => "#ifdef " + k + "\ninput.p += 0.01;\n#endif\n")) + "return input.eye;");
            var result = InterfaceVariants(code, keywords);
            Assert.That(result.Complete, Is.True, result.Issue);
            Assert.That(result.Samples, Is.EqualTo(1));
        }

        [TestCase("field")] [TestCase("type")] [TestCase("argument")] [TestCase("macro")]
        public void CombinedShaderInterfaceFindsInputsIntroducedByAnotherVariant(string change)
        {
            string code = InterfaceShader;
            if (change == "field") code = code.Replace("p:POSITION;", "p:POSITION;\n#if ACTIVE\nuint id:BLENDINDICES;\n#endif\n");
            if (change == "type") code = "struct Other {uint id:BLENDINDICES;};\n" + code.Replace("vert(Input input)", "vert(\n#if ACTIVE\nOther\n#else\nInput\n#endif\ninput)");
            if (change == "argument") code = "struct Other {uint id:BLENDINDICES;};\n" + code.Replace("vert(Input input)", "vert(Input input\n#if ACTIVE\n, Other extra\n#endif\n)");
            if (change == "macro") code = "#if ACTIVE\n#define INDEX SV_ ## VertexID\n#else\n#define INDEX TEXCOORD0\n#endif\n" + code.Replace("p:POSITION;", "p:POSITION;uint id:INDEX;");
            var result = InterfaceVariants(code, "ACTIVE");
            Assert.That(result.Complete, Is.False);
            Assert.That(result.InputLive, Is.True, result.Issue);
            Assert.That(result.Samples, Is.EqualTo(2));
        }

        [TestCase("SHADER_STAGE_FRAGMENT")] [TestCase("SHADER_STAGE_VERTEX")]
        public void CombinedShaderInterfaceDoesNotAssumeMissingStageBranchesAreDead(string stage)
        {
            string code = InterfaceShader.Replace("frag(Varying input)", "frag(Varying input\n#if defined(" + stage + ")\n,uint id:SV_PrimitiveID\n#endif\n)");
            var result = InterfaceVariants(code);
            Assert.That(result.Complete, Is.False);
            Assert.That(result.Issue, Does.Contain("stage-specific"));
        }

        [TestCase("nested")] [TestCase("alias")] [TestCase("pastedType")]
        public void CombinedShaderInterfaceFollowsUnusedCarrierTypesIntoNewInputBindings(string change)
        {
            string types = "struct Carrier {uint id:BLENDINDICES;};\n";
            string input = "Carrier";
            if (change == "nested") { types += "struct Wrapper {Carrier member;};\n"; input = "Wrapper"; }
            if (change == "alias") { types += "typedef Carrier Alias;\n"; input = "Alias"; }
            if (change == "pastedType") { types += "#define CAT(a,b) a ## b\n"; input = "CAT(Car,rier)"; }
            string code = types + InterfaceShader.Replace("vert(Input input)", "vert(Input input\n#if ACTIVE\n," + input + " extra\n#endif\n)");
            var result = InterfaceVariants(code, "ACTIVE");
            Assert.That(result.Complete, Is.False);
            Assert.That(result.Samples, Is.EqualTo(2));
            if (change != "alias") Assert.That(result.InputLive, Is.True, result.Issue);
        }

        [TestCase(BuildTarget.Android)] [TestCase(BuildTarget.StandaloneWindows64)] [TestCase(BuildTarget.iOS)]
        public void MobileToonStandardHasNoMeshIndexInputOnSupportedTargets(BuildTarget target)
        {
            if (target == BuildTarget.Android && !PlayerSettings.GetGraphicsAPIs(target).Contains(GraphicsDeviceType.OpenGLES3))
                Assert.Ignore("This regression case requires the Android OpenGLES3 backend.");
            var shader = Shader.Find("VRChat/Mobile/Toon Standard");
            if (shader == null) Assert.Ignore("The installed VRChat SDK does not include Toon Standard.");
            var inputs = new ShaderPropertyUsage().MeshInputs;
            Assert.That(inputs.Issue(shader, false, target), Is.Null, string.Join("\n", inputs.UnitDiagnostics));
            if (target == BuildTarget.Android) Assert.That(inputs.UnitDiagnostics.Any(d => d.Contains("interface samples=")), Is.True);
        }

        [Test]
        public void CombinedShaderInterfaceCoverageIsReusableAcrossAnalysisInstances()
        {
            if (!PlayerSettings.GetGraphicsAPIs(BuildTarget.Android).Contains(GraphicsDeviceType.OpenGLES3))
                Assert.Ignore("This cache regression requires the Android OpenGLES3 backend.");
            var shader = Shader.Find("VRChat/Mobile/Toon Standard");
            if (shader == null) Assert.Ignore("The installed VRChat SDK does not include Toon Standard.");
            ShaderMeshInputs.CacheCompleteCoverage = true;
            ShaderMeshInputs.CacheCompletedUnits = true;
            Assert.That(new ShaderPropertyUsage().MeshInputs.Issue(shader, false, BuildTarget.Android), Is.Null);
            var next = new ShaderPropertyUsage().MeshInputs;
            Assert.That(next.Issue(shader, false, BuildTarget.Android), Is.Null);
            Assert.That(next.PreprocessCalls, Is.Zero, "A complete target-specific certificate needs no repeated native preprocessing.");
        }
    }
}
