using System;
using System.Collections.Generic;
using System.IO;
using Noname.AvatarTools.Analysis;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase("", "", true)]
        [TestCase("Conservative True", "", false)]
        [TestCase("Conservative True", "Conservative False", true)]
        [TestCase("Conservative False", "Conservative True", false)]
        [TestCase("Conservative [_State]", "", false)]
        [TestCase("Conservative [_State]", "Conservative False", true)]
        [TestCase("", "Conservative [_State]", false)]
        [TestCase("", "// Conservative True\n", true)]
        [TestCase("", "Tags{\"Conservative\"=\"True\"}", true)]
        [TestCase("", "HLSLPROGRAM\nfloat Conservative; // True\nENDHLSL\n", true)]
        public void ShaderRasterizationState_UsesInheritedRasterCommands(string inherited, string local, bool safe)
        {
            string source = "Shader \"Probe\" { Properties{ Conservative(\"Conservative True\",Float)=1 } SubShader { " +
                inherited + " Pass { " + local + " } } }";
            Assert.That(ShaderRasterizationState.Parse(source).Issue() == null, Is.EqualTo(safe));
        }

        [TestCase("Safe", true)] [TestCase("Unsafe", false)] [TestCase("Missing", false)]
        public void ShaderRasterizationState_ResolvesNamedPassCoverage(string name, bool safe)
        {
            const string source = "Shader \"Probe\" { SubShader { Conservative True " +
                "Pass { Name \"Safe\" Conservative False } Pass { Name \"Unsafe\" } } }";
            Assert.That(ShaderRasterizationState.Parse(source).Issue(new HashSet<string>(new[] { name }, StringComparer.OrdinalIgnoreCase)) == null,
                Is.EqualTo(safe));
        }

        [TestCase("Conservative True", false)] [TestCase("Conservative False", true)]
        public void ShaderRasterizationState_SurfaceProgramsAndImportsRespectInheritedState(string state, bool safe)
        {
            Assert.That(ShaderRasterizationState.Parse("Shader \"Probe\"{SubShader{" + state +
                " CGPROGRAM\n#pragma surface surf Standard\nENDCG\n}}").Issue() == null, Is.EqualTo(safe));
            Assert.That(ShaderRasterizationState.Parse("Shader \"Probe\"{SubShader{" + state + " UsePass \"Other/Pass\"}}").Issue() == null,
                Is.EqualTo(safe));
        }

        [Test]
        public void ShaderRasterizationState_GrabPassIsAnObservableDrawEffect()
        {
            Assert.That(ShaderRasterizationState.Parse("Shader \"Probe\" { SubShader { GrabPass { \"_CopiedScene\" } Pass {} } }").Issue(),
                Does.Contain("GrabPass"));
        }

        [TestCase(true, false)] [TestCase(false, false)]
        [TestCase(true, true)] [TestCase(false, true)]
        public void ShaderStateInputs_OnlyNamedImportsReachDrawContract(bool native, bool fallback)
        {
            string directory = ImportedSourceDirectory();
            string name = "Hidden/ALTO/StateScopes/" + Guid.NewGuid().ToString("N");
            try
            {
                Shader Asset(string key, string text)
                {
                    if (native) return ImportedSourceAsset(directory, key, text);
                    string path = directory + "/" + key + ".shader";
                    File.WriteAllText(path, text);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                    return AssetDatabase.LoadAssetAtPath<Shader>(path);
                }

                const string props = " Properties { _Src(\"Source\",Float)=1 _Border(\"Border\",Float)=1 " +
                    "_Test(\"Test\",Float)=4 _Cull(\"Cull\",Float)=0 } ";
                Asset("Owner", "Shader \"" + name + "\"{" + props + "SubShader{ Cull [_Cull] " +
                    ImportedSourcePass(false, "MAIN").Replace("HLSLPROGRAM", "Blend [_Src] Zero\nHLSLPROGRAM") +
                    ImportedSourcePass(false, "SECOND").Replace("HLSLPROGRAM", "ZTest [_Test]\nHLSLPROGRAM") +
                    ImportedSourcePass(false, "BORDER").Replace("HLSLPROGRAM", "Blend [_Border] Zero\nHLSLPROGRAM") +
                    "} Fallback Off }");
                var shader = Asset("Root", "Shader \"" + name + "/Root\"{" + props + "SubShader{UsePass \"" +
                    name + "/MAIN\" UsePass \"" + name + "/SECOND\"}" +
                    (fallback ? "Fallback \"" + name + "\"" : "Fallback Off") + "}");
                var programs = new ShaderPropertyUsage().GetPrograms(shader);
                Assert.That(programs.Uncertain, Is.Null);
                Assert.That(programs.ShaderLabStatesComplete, Is.True, programs.ShaderLabStateIssue);
                var inputs = programs.ShaderLabStateIdentifiers;
                Assert.That(inputs, Does.Contain("_Cull"));
                Assert.That(inputs, Does.Contain("_Src"));
                Assert.That(inputs, Does.Contain("_Test"));
                Assert.That(inputs.Contains("_Border"), Is.EqualTo(fallback));
            }
            finally { AssetDatabase.DeleteAsset(directory); }
        }

        [Test]
        public void ShaderStateInputs_SelectionIsConservativeForMultipleSubshadersOrUnknownImports()
        {
            const string source = "Shader \"Test\"{ Properties{ _Prop(\"Label\",Float)=0 } SubShader{Cull [_Face] ZWrite [__Program] ZTest [__Include] " +
                "Pass{Name \"same\" Stencil{ Ref [_A] }} Pass{Name \"EXTRA\" ZTest [_Extra]} } " +
                "SubShader{Pass{Name \"SAME\" Blend [_B] Zero}}}";
            var facts = ShaderPropertyUsage.LabSummary.Get(source);
            var result = new HashSet<string>(StringComparer.Ordinal);
            facts.Rasterization.IncludeStateInputs(result, new HashSet<string> { "Same" }, facts.StateIdentifiers);
            Assert.That(result, Is.SupersetOf(new[] { "_A", "_B", "_Face", "__Program", "__Include" }));
            Assert.That(result, Does.Not.Contain("_Prop"));
            Assert.That(result, Does.Not.Contain("_Extra"));
            facts.Rasterization.IncludeStateInputs(result, new HashSet<string> { "missing" }, facts.StateIdentifiers);
            Assert.That(result, Does.Contain("_Extra"));
        }

        [TestCase(false, false)] [TestCase(false, true)] [TestCase(true, false)]
        public void ShaderRasterizationState_NativeDependenciesIncludeFallbackAndSelectedImports(bool fallback, bool unsafePass)
        {
            string directory = "Assets/__ALTORasterState_" + Guid.NewGuid().ToString("N"); Directory.CreateDirectory(directory);
            string shaderName = "Hidden/ALTO/RasterSource/" + Guid.NewGuid().ToString("N");
            const string program = "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
                "float4 vert(float4 p:POSITION):SV_POSITION{return p;}\nfloat4 frag():SV_Target{return 1;}\nENDHLSL\n";
            try
            {
                string sourcePath = directory + "/Source.shader", mainPath = directory + "/Main.shader";
                File.WriteAllText(sourcePath, "Shader \"" + shaderName + "\"{SubShader{" +
                    "Pass {Name \"SAFE\" Conservative False\n" + program + "} Pass {Name \"UNSAFE\" Conservative True\n" + program + "}} Fallback Off}");
                AssetDatabase.ImportAsset(sourcePath, ImportAssetOptions.ForceSynchronousImport);
                File.WriteAllText(mainPath, "Shader \"" + shaderName + "/Main\"{SubShader{" +
                    (fallback ? "Pass{\n" + program + "}" : "UsePass \"" + shaderName + (unsafePass ? "/UNSAFE\"" : "/SAFE\"")) + "}" +
                    (fallback ? "Fallback \"" + shaderName + "\"" : "Fallback Off") + "}");
                AssetDatabase.ImportAsset(mainPath, ImportAssetOptions.ForceSynchronousImport);
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(mainPath);
                var sources = new ShaderPropertyUsage();
                Assert.That(sources.GetPrograms(shader).Uncertain, Is.Null);
                Assert.That(sources.GetPrograms(shader).DegenerateRasterizationIssue == null, Is.EqualTo(!fallback && !unsafePass));
            }
            finally { AssetDatabase.DeleteAsset(directory); }
        }
    }
}
