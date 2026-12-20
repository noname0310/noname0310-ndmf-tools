using System;
using System.Collections.Generic;
using System.Threading;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed class ShaderValidationReuseTests
    {
        private const string Header = "#line 1 \"\"\n";
        private const string Placeholder = "static const int OPTION = 0;\n";
        private const string Other = "static const int OTHER = 0;\n";
        private const string Body = "#line 12 \"surface.cginc\"\n#pragma warning ( disable : 3205 )\nfloat4 vert() : SV_POSITION { return 1; }\n";
        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal) { "OPTION" };

        private static string Layout(string source) =>
            ShaderVariantPrelude.LayoutInput(source, ShaderConstantInputs.Normalize(source), Keywords);

        [Test]
        public void OnlyTheUnusedInjectedKeywordIsRemoved()
        {
            var source = Header + Other + Placeholder + Body + "static const int AUTHORED = 0;\n";
            string expected = ShaderConstantInputs.Normalize(source.Replace(Placeholder, ""));
            Assert.That(Layout(source), Is.EqualTo(expected));
            Assert.That(Layout(Header + Placeholder + Other + Body), Is.EqualTo(Layout(Header + Other + Body)));
            Assert.That(Layout(Header + Placeholder + Body), Is.EqualTo(Layout(Header + Body)));
        }

        [TestCase("float f(){return OPTION;}")]
        [TestCase("float LONGER_OPTION;")]
        [TestCase("static const int OPTION = 0;")]
        [TestCase("float x = __LINE__;")]
        [TestCase("#define MAKE(a,b) a ## b\nfloat x = MAKE(OPT,ION);")]
        [TestCase("float x = OPT\\\nION;")]
        [TestCase("float x = OPT\\\r\nION;")]
        [TestCase("float x = 1 + \\\n2;")]
        [TestCase("#include \"remaining.hlsl\"")]
        public void AmbiguousOrObservableDeclarationsKeepTheOriginalLayoutInput(string body)
        {
            string source = Header + Placeholder + Body + body;
            Assert.That(Layout(source), Is.EqualTo(ShaderConstantInputs.Normalize(source)));
        }

        [Test]
        public void MalformedHeadersAndShaderDeclarationsAreNotPlaceholders()
        {
            foreach (var source in new[] { Placeholder + Body, Header + Placeholder, Body + Placeholder,
                Header + Placeholder.Replace("0;", "1;") + Body, Header + "float x;\n" + Placeholder + Body,
                Header + "static const int OPTION = 0; float other;\n" + Body,
                Header + Other + Body, Header + "\n" + Placeholder + Body })
                Assert.That(Layout(source), Is.EqualTo(ShaderConstantInputs.Normalize(source)), source);
        }

        [Test]
        public void RemovingUnusedKeywordKeepsNativeBytecode()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Requires D3DCompile.");
            const string text = Header + Placeholder + Other + Body;
            byte[] Compile(string code)
            {
                Assert.That(D3DShaderInputs.TryCompileBytecode(code, "vert", ShaderType.Vertex,
                    out var data, out string message), Is.True, message);
                return data;
            }
            CollectionAssert.AreEqual(Compile(ShaderConstantInputs.Normalize(text)), Compile(Layout(text)));
        }

        [Test]
        public void EquivalentInputsStillRunEveryProofAndConfirmEachTier()
        {
            int proofs = 0, compiles = 0;
            var confirmed = new List<GraphicsTier>();
            using var checks = new D3DVariantChecks((_, t) => confirmed.Add(t), text =>
            {
                Interlocked.Increment(ref compiles);
                return text;
            }, 3);
            foreach (var tier in ShaderMeshInputs.Tiers)
            foreach (var program in new[] { Header + Placeholder + Body, Header + Body })
                checks.Enqueue(program, Array.Empty<string>(), tier, text =>
                {
                    Interlocked.Increment(ref proofs);
                    return Layout(text);
                });
            checks.Finish();
            Assert.That(proofs, Is.EqualTo(6));
            Assert.That(compiles, Is.EqualTo(1));
            CollectionAssert.AreEqual(ShaderMeshInputs.Tiers, confirmed);
        }

        [Test]
        public void NativeTierProjectionComparesTheCompleteSetAndPreservesMissingMetadata()
        {
            var a = (BuiltinShaderDefine)1;
            var b = (BuiltinShaderDefine)2;
            var t = ShaderMeshInputs.Tiers;
            var map = ShaderCompilerTiers.Group(level =>
                level == t[0] ? new[] { a, b } : level == t[1] ? new[] { a } : new[] { b, a });
            CollectionAssert.AreEqual(new[] { t[0], t[1] }, map.Distinct);
            Assert.That(map.Representative(t[2]), Is.EqualTo(t[0]));
            Assert.That(map.Representative(t[1]), Is.EqualTo(t[1]));
            Assert.That(map.Representative((GraphicsTier)99), Is.EqualTo((GraphicsTier)99));
            Assert.That(ShaderCompilerTiers.Group(level => level == t[2] ? null : new[] { a }),
                Is.SameAs(ShaderCompilerTiers.Separate));
        }

        [Test]
        public void TierSelectionAndIncompleteDependenciesVetoReuse()
        {
            var proof = new ShaderPropertyUsage.Proof();
            var programs = new ShaderPropertyUsage.Programs();
            Assert.That(ShaderCompilerTiers.ReadsTier(proof, programs), Is.False);
            foreach (string name in new[] { "hardware_tier_variants", "UNITY_HARDWARE_TIER1",
                         "UNITY_HARDWARE_TIER2", "UNITY_HARDWARE_TIER3" })
            {
                proof.Tokens.Add(name);
                Assert.That(ShaderCompilerTiers.ReadsTier(proof, programs), Is.True);
                proof.Tokens.Remove(name);
            }
            proof.UnknownTokens = true;
            Assert.That(ShaderCompilerTiers.ReadsTier(proof, programs), Is.True);
            proof.UnknownTokens = false;
            programs.NativeDependenciesComplete = false;
            Assert.That(ShaderCompilerTiers.ReadsTier(proof, programs), Is.True);
            programs.NativeDependenciesComplete = true;
            programs.Uncertain = "unresolved imported pass";
            Assert.That(ShaderCompilerTiers.ReadsTier(proof, programs), Is.True);
        }
    }

    public sealed partial class MaterialDrawTests
    {
        [Test]
        public void CachedOriginalNeverAuthorizesAChangedRowProgram()
        {
            RequireD3D();
            if (!ContentFactCache.Enabled) Assert.Ignore("Requires compiler identities.");
            var shader = Fixture();
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            b.SetFloat("_Power", 0.37f);
            var sources = new ShaderPropertyUsage();
            var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out var reason), Is.True, reason);
            var program = new MaterialProgramSource(shader, true);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, linked: true);
            var carrier = new MaterialRowShader.Carrier(1);
            var text = MaterialRowShader.Generate(program, plan, rows, carrier);
            Shader Import(string code) => SharedShaderConstantSource.ImportRows(shader, code, sources,
                BuildTarget.StandaloneWindows64, new MaterialRowShader.LinkedProof(plan, rows, program, carrier));
            Assert.That(Own(Import(text)), Is.Not.Null);
            int hits = sources.Artifacts.PreprocessHits;
            var changed = text.Replace("ENDHLSL", "\nfloat ExtraFunction(float x) { return x; }\nENDHLSL");
            Assert.That(changed, Is.Not.EqualTo(text));
            Assert.Throws<InvalidOperationException>(() => Own(Import(changed)));
            Assert.That(sources.Artifacts.PreprocessHits, Is.GreaterThan(hits));
        }
    }
}
