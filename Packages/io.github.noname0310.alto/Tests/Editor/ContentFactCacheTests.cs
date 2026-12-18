using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Noname.AvatarTools.Analysis;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed class ContentFactCacheTests
    {
        private string directory;
        [SetUp] public void SetUp()
        { directory = Path.Combine(Path.GetTempPath(), "ALTO-Facts-" + Guid.NewGuid().ToString("N")); ContentFactCache.Enabled = true; }
        [TearDown] public void TearDown()
        {
            ContentFactCache.Enabled = true;
            if (Directory.Exists(directory)) { foreach (string file in Directory.GetFiles(directory)) File.Delete(file); Directory.Delete(directory); }
        }

        [Test] public void DeclarationAccessPreservesWritesAndMacroExclusionsAcrossDraws()
        {
            var cache = new ContentFactCache(directory, "v1", AnalysisCacheContracts.Revision);
            string text = new string(' ', 32769) + "\n#define _Alias x\nfloat _Value; float _Other;\n" +
                "float f() { _Other = 2; return _Value; }";
            var first = ShaderSourceConstants.AnalyzeDeclarations(text, new[] { "_Value", "_Other" }, cache);
            Assert.That(first.Defined, Does.Contain("_Alias"));
            Assert.That(first.ReadOnly, Is.EquivalentTo(new[] { "_Value" }));
            var again = ShaderSourceConstants.AnalyzeDeclarations(text, new[] { "_Other", "_Value" }, cache);
            Assert.That(again.Defined, Is.EquivalentTo(first.Defined));
            Assert.That(again.ReadOnly, Is.EquivalentTo(first.ReadOnly));
            var changed = ShaderSourceConstants.AnalyzeDeclarations(text.Replace("_Other =", "_Value ="),
                new[] { "_Other", "_Value" }, cache);
            Assert.That(changed.ReadOnly, Is.EquivalentTo(new[] { "_Other" }));
            Assert.That(ShaderSourceConstants.AnalyzeDeclarations(text, new[] { "_Other" }, cache).ReadOnly, Is.Empty);
            var counts = cache.Snapshot()[AnalysisCacheContracts.ShaderDeclarationAccess];
            Assert.That(counts.Hits, Is.EqualTo(1));
            Assert.That(counts.Misses, Is.EqualTo(3));
            Assert.Throws<InvalidOperationException>(() => ShaderSourceConstants.AnalyzeDeclarations(
                text + "\n#define half int\n", new[] { "_Value" }, cache));
        }

        [Test] public void MaterialDrawInputReuseRequiresAllNamesAndExactFloatValues()
        {
            var a = new Dictionary<string, float>(StringComparer.Ordinal) { ["_A"] = 0, ["_B"] = .5f };
            var b = new Dictionary<string, float>(StringComparer.Ordinal) { ["_B"] = .5f, ["_A"] = 0 };
            Assert.That(Materials.MaterialDrawAssets.SameInputs(a, b), Is.True);
            b["_A"] = BitConverter.Int32BitsToSingle(int.MinValue);
            Assert.That(Materials.MaterialDrawAssets.SameInputs(a, b), Is.False);
            b.Remove("_A");
            Assert.That(Materials.MaterialDrawAssets.SameInputs(a, b), Is.False);
            b["_a"] = 0;
            Assert.That(Materials.MaterialDrawAssets.SameInputs(a, b), Is.False);
        }

        [Test] public void FactCacheUsesExactContentsAndUnambiguousKeys()
        {
            var cache = new ContentFactCache(directory, "v1");
            Assert.That(ContentFactCache.TextDigest(new string(new[] { 'a', 'b' })), Is.EqualTo(ContentFactCache.TextDigest("ab")));
            Assert.That(ContentFactCache.TextDigest("\ud800"), Is.Not.EqualTo(ContentFactCache.TextDigest("\ud801")));
            Assert.That(cache.Key("one", "a|b", "c"), Is.Not.EqualTo(cache.Key("one", "a", "b|c")));
            Assert.That(cache.Key("one", new string[] { null }), Is.Not.EqualTo(cache.Key("one", "")));
            Assert.That(cache.Key("one", "a"), Is.Not.EqualTo(cache.Key("two", "a")));
            Assert.That(cache.Key("one", "a"), Is.Not.EqualTo(new ContentFactCache(directory, "v2").Key("one", "a")));
        }

        [Test] public void NativeContentDigestMatchesManagedSha256IncludingRawUtf16()
        {
            foreach (int size in new[] { 0, 17, 4096, 65537, 1048576 })
            {
                var bytes = new byte[size]; new Random(81).NextBytes(bytes);
                Assert.That(ContentDigest.Bytes(bytes), Is.EqualTo(ContentDigest.Bytes(bytes, managed: true)));
            }
            string text = new string('x', 32768) + "\ud800\ud801\udc00\uffff";
            var raw = new byte[text.Length * 2];
            for (int i = 0; i < text.Length; i++) { raw[i * 2] = (byte)text[i]; raw[i * 2 + 1] = (byte)(text[i] >> 8); }
            Assert.That(ContentFactCache.TextDigest(text), Is.EqualTo(BitConverter.ToString(ContentDigest.Bytes(raw, managed: true)).Replace("-", "").ToLowerInvariant()));
        }

        [Test] public void FactProducerVersionsInvalidateOnlyDependentRecords()
        {
            string Revision(string kind) => kind == "compiler" ? "compiler/1" : kind == "proof" ? "compiler/1/proof/1" : null;
            string Updated(string kind) => kind == "compiler" ? "compiler/1" : kind == "proof" ? "compiler/1/proof/2" : null;
            var before = new ContentFactCache(directory, "environment", Revision);
            before.Store("compiler", before.Key("compiler", "program"), writer => writer.Write(11));
            before.Store("proof", before.Key("proof", "program"), writer => writer.Write(22));
            var after = new ContentFactCache(directory, "environment", Updated);
            Assert.That(after.TryRead("compiler", after.Key("compiler", "program"), r => r.ReadInt32(), out int value), Is.True);
            Assert.That(value, Is.EqualTo(11));
            Assert.That(after.TryRead("proof", after.Key("proof", "program"), r => r.ReadInt32(), out _), Is.False);
            Assert.That(after.Key("unregistered", "program"), Is.Null);
            Assert.That(new ContentFactCache(directory, "other environment", Updated).Key("compiler", "program"),
                Is.Not.EqualTo(after.Key("compiler", "program")));
        }

        [Test] public void ReplacingAnOrdinaryRecordWithABlobEvictsTheResidentValue()
        {
            var cache = new ContentFactCache(directory, "v1");
            var key = cache.Key("kind", "program");
            cache.Store("kind", key, writer => writer.Write((byte)1));
            Assert.That(cache.TryRead("kind", key, r => r.ReadByte(), out byte original));
            Assert.That(original, Is.EqualTo(1));
            var bytes = new byte[] { 2 };
            cache.StoreBlob("kind", key, bytes);
            bytes[0] = 3;
            Assert.That(cache.TryRead("kind", key, r => r.ReadByte(), out byte updated));
            Assert.That(updated, Is.EqualTo(2));
        }

        [Test] public void InvalidStringPrefixCannotAbortFactLookup()
        {
            var cache = new ContentFactCache(directory, "v1");
            var key = cache.Key("kind", "program");
            cache.Store("kind", key, writer => writer.Write(1));
            var file = Directory.GetFiles(directory, "*.bin").Single();
            var bytes = File.ReadAllBytes(file);
            for (int i = 4; i < 9; i++) bytes[i] = 0x80;
            File.WriteAllBytes(file, bytes);
            cache = new ContentFactCache(directory, "v1");
            Assert.That(cache.TryRead("kind", key, r => r.ReadInt32(), out _), Is.False);
            cache.Store("kind", key, writer => writer.Write(2));
            Assert.That(new ContentFactCache(directory, "v1").TryRead("kind", key, r => r.ReadInt32(), out int n));
            Assert.That(n, Is.EqualTo(2));
        }

        [Test] public void PersistentFactContractsAreExplicit()
        {
            foreach (string kind in new[] { "shader lexical summary", "shaderlab summary", "shader declarations",
                "shader specialization", "shader preprocessing", "native shader environment", "native shader dependencies",
                "native shader preprocessing", "native shader program", "native shader input evidence", "shader input slices",
                "native shader build inputs", "complete shader input coverage", "completed shader unit coverage",
                "shader source rewrite dependencies", "source shader constants", "runtime shared shader constants",
                "runtime shared shader constants retained", AnalysisCacheContracts.MaterialRowValidation,
                AnalysisCacheContracts.NativeVariantSources, AnalysisCacheContracts.MaterialBindingLayout,
                AnalysisCacheContracts.PassVariantDirectives, AnalysisCacheContracts.ShaderDeclarationAccess,
                AnalysisCacheContracts.D3DLayoutDigest })
                Assert.That(AnalysisCacheContracts.Revision(kind), Is.Not.Null.And.Not.Empty, kind);
            Assert.That(AnalysisCacheContracts.Revision("unknown producer"), Is.Null);
        }

        [Test] public void LayoutDigestPersistsOnlyForTheExactSuccessfulD3DRequest()
        {
            var cache = new ContentFactCache(directory, "test", AnalysisCacheContracts.Revision);
            int calls = 0;
            byte[] Compile(string s, string e, ShaderType t) => ++calls == 1 ? null :
                Enumerable.Repeat((byte)calls, 32).ToArray();
            string Resolve(string text = "static float x=1;", string entry = "vert", ShaderType stage = ShaderType.Vertex,
                string compiler = "compiler and flags") => D3DVariantLayout.Resolve(text, entry, stage, compiler, cache, Compile);
            Assert.That(Resolve(), Is.Null);
            string baseline = Resolve();
            Assert.That(baseline, Is.Not.Null);
            cache = new ContentFactCache(directory, "test", AnalysisCacheContracts.Revision);
            Assert.That(Resolve(), Is.EqualTo(baseline));
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(Resolve("static float x=0;"), Is.Not.EqualTo(baseline));
            Assert.That(Resolve(entry: "vert2"), Is.Not.EqualTo(baseline));
            Assert.That(Resolve(stage: ShaderType.Fragment), Is.Not.EqualTo(baseline));
            Assert.That(Resolve(compiler: "different flags"), Is.Not.EqualTo(baseline));
            Assert.That(Resolve(compiler: null), Is.Not.EqualTo(Resolve(compiler: null)));
            Assert.That(calls, Is.EqualTo(8));
            ContentFactCache.Enabled = false;
            Assert.That(Resolve(), Is.Not.EqualTo(baseline));
            ContentFactCache.Enabled = true;
            Assert.That(Resolve(), Is.EqualTo(baseline));
            string key = cache.Key(AnalysisCacheContracts.D3DLayoutDigest, "compiler and flags", "Vertex",
                "vert", ContentFactCache.TextDigest("static float x=1;"));
            cache.Store(AnalysisCacheContracts.D3DLayoutDigest, key, w => w.Write((byte)0));
            var repaired = Resolve();
            Assert.That(repaired, Is.Not.Null.And.Not.EqualTo(baseline));
            Assert.That(Resolve(), Is.EqualTo(repaired));
            Assert.That(calls, Is.EqualTo(10));
        }

        [Test] public void NativeVariantSourcesRequireCompletePagesAndTheExactCompilerInputs()
        {
            var cache = new ContentFactCache(directory, "test", AnalysisCacheContracts.Revision);
            var keywords = Enumerable.Range(0, 11).Select(i => new[] { "FOG", "MODE_" + i }).ToArray();
            var tiers = new[] { GraphicsTier.Tier1, GraphicsTier.Tier2 };
            ShaderVariantSources Open(string id = "import", int subshader = 0, int pass = 1,
                ShaderType stage = ShaderType.Vertex, BuildTarget target = BuildTarget.StandaloneWindows64) =>
                new(cache, id, subshader, pass, stage, target, keywords, tiers);
            string Text(int n) => "#line 5 \"texture.hlsl\"\n // α " + n;
            using (var partial = Open())
            {
                Assert.That(partial.Read(0, 1), Is.Null);
                partial.Record(0, 1, "partial");
            }
            using (var first = Open())
            for (int n = 0; n < 22; n++)
            {
                Assert.That(first.Read(n / 2, n % 2), Is.Null);
                first.Record(n / 2, n % 2, Text(n));
            }
            using (var again = Open())
            {
                Assert.That(again.Read(0, 0), Is.Null, "The early rejection probe stays live.");
                for (int n = 1; n < 22; n++)
                    Assert.That(again.Read(n / 2, n % 2), Is.EqualTo(Text(n)));
            }
            foreach (var other in new[] { Open(null), Open("changed"), Open(pass: 0), Open(subshader: 1),
                Open(stage: ShaderType.Fragment), Open(target: BuildTarget.StandaloneWindows) })
                using (other) Assert.That(other.Read(0, 1), Is.Null);
            keywords[2] = new[] { "OTHER" };
            using (var changed = Open())
            {
                Assert.That(changed.Read(0, 1), Is.Null);
                Assert.That(changed.Read(10, 1), Is.EqualTo(Text(21)), "Only the affected page is invalidated.");
            }
            tiers[1] = GraphicsTier.Tier3;
            using (var changed = Open()) Assert.That(changed.Read(10, 1), Is.Null);
            tiers[1] = GraphicsTier.Tier2;
            foreach (var file in Directory.GetFiles(directory)) File.WriteAllBytes(file, new byte[] { 1, 2 });
            using (var damaged = Open()) Assert.That(damaged.Read(10, 1), Is.Null);
        }

        [Test] public void ShaderCachesShareByteBudgetAndRetainRecentlyUsedFacts()
        {
            string sibling = directory + "-shader";
            Directory.CreateDirectory(directory); Directory.CreateDirectory(sibling);
            try
            {
                string used = Path.Combine(directory, "used.bin"), stale = Path.Combine(sibling, "stale.bin"), added = Path.Combine(sibling, "added.bin");
                File.WriteAllBytes(used, new byte[100]); File.WriteAllBytes(stale, new byte[100]);
                File.SetLastWriteTimeUtc(used, DateTime.UtcNow.AddDays(-2));
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-1));
                var budget = new AnalysisCacheDiskBudget(new[] { directory, sibling }, 250);
                budget.Stored(100); budget.Used(used);
                File.WriteAllBytes(added, new byte[100]); budget.Stored(100);
                Assert.That(File.Exists(used), Is.True); Assert.That(File.Exists(added), Is.True);
                Assert.That(File.Exists(stale), Is.False, "The byte limit is shared across cache families; use, not creation, controls eviction.");
                budget.Stored(100);
                Assert.That(File.Exists(used), Is.True, "An overestimate must be measured before eviction.");
                Assert.That(File.Exists(added), Is.True);
                Assert.That(AnalysisCacheDiskBudget.MaximumBytes, Is.EqualTo(100L * 1024 * 1024 * 1024));
            }
            finally { foreach (string file in Directory.GetFiles(sibling)) File.Delete(file); Directory.Delete(sibling); }
        }

        [Test] public void FactCacheSurvivesReloadAndRejectsCorruptStorage()
        {
            var cache = new ContentFactCache(directory, "v1"); string key = cache.Key("test", "source");
            cache.Store("test", key, writer => writer.Write(42));
            Assert.That(new ContentFactCache(directory, "v1").TryRead("test", key, r => r.ReadInt32(), out int value), Is.True);
            Assert.That(value, Is.EqualTo(42));
            string path = Directory.GetFiles(directory).Single(); byte[] bytes = File.ReadAllBytes(path); bytes[bytes.Length - 1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Assert.That(new ContentFactCache(directory, "v1").TryRead("test", key, r => r.ReadInt32(), out _), Is.False);
            ContentFactCache.Enabled = false;
            Assert.That(cache.TryRead("test", key, r => r.ReadInt32(), out _), Is.False);
        }

        [Test] public void NativeProgramArtifactsRoundTripRecursiveBindingsAndNullCollections()
        {
            var program = new ShaderNativeProgram { Success = true, ShaderData = new byte[] { 1, 2, 3 },
                Attributes = new[] { UnityEngine.Rendering.VertexAttribute.Position, UnityEngine.Rendering.VertexAttribute.TexCoord7 },
                ConstantBuffers = new[] { new ShaderNativeProgram.Buffer { Name = "cb:;\u2603", Size = 80, Fields = new[] {
                    new ShaderNativeProgram.Field { Name = "outer", Index = 16, ConstantType = (UnityEngine.Rendering.ShaderConstantType)2,
                        DataType = (UnityEngine.Rendering.ShaderParamType)0, StructSize = 16, ArraySize = 3, Rows = 1, Columns = 4,
                        StructFields = new[] { new ShaderNativeProgram.Field { Name = "inner", Index = 4, Rows = 1, Columns = 1, StructFields = null } } },
                    new ShaderNativeProgram.Field { Name = null, StructFields = Array.Empty<ShaderNativeProgram.Field>() } } } },
                TextureBindings = new[] { new ShaderNativeProgram.Texture { Name = "_Texture", Index = 2, SamplerIndex = -1, ArraySize = 4,
                    Multisampled = true, Dim = UnityEngine.Rendering.TextureDimension.Tex2DArray } } };
            byte[] Encode(ShaderNativeProgram value) { using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream); value.Write(writer); return stream.ToArray(); }
            byte[] bytes = Encode(program);
            var loaded = ShaderNativeProgram.Read(new BinaryReader(new MemoryStream(bytes)));
            Assert.That(Encode(loaded), Is.EqualTo(bytes));
            Assert.That(loaded.ConstantBuffers[0].Fields[0].StructFields[0].Name, Is.EqualTo("inner"));
            Assert.That(loaded.ConstantBuffers[0].Fields[1].StructFields, Is.Empty);
            Assert.That(loaded.ConstantBuffers[0].Fields[0].StructFields[0].StructFields, Is.Null);
            Assert.Throws<EndOfStreamException>(() => ShaderNativeProgram.Read(new BinaryReader(new MemoryStream(bytes.Take(bytes.Length - 1).ToArray()))));
        }

        [Test] public void CachedDeclarationsRemainIndependentOfMaterialValuesAndCallerMutation()
        {
            string source = "float _Gate; float _Other; float4 vert() : SV_Position {return _Gate + _Other;} // " + Guid.NewGuid();
            var first = ShaderConstantInputs.PrepareCached(source); var original = ShaderConstantInputs.Prepare(source);
            var values = new Dictionary<string, float> { ["_Gate"] = 0 };
            Assert.That(first.Apply(values, out _), Is.EqualTo(original.Apply(values, out _)));
            first.Declarations.Clear();
            var second = ShaderConstantInputs.PrepareCached(new string(source.ToCharArray())); values["_Gate"] = 1;
            Assert.That(second.Apply(values, out _), Is.EqualTo(original.Apply(values, out _)));
        }

        [Test] public void FullShaderInterpretationSeparatesEmittedNamesFromControlInputs()
        {
            string id = "/" + Guid.NewGuid().ToString("N") + "/shared.hlsl";
            string[] keys = { "OPTION" };
            var source = new ShaderPreprocessorGraph.Source(id,
                "#if OPTION\nfloat _Visible;\n#else\nuint id : SV_VertexID;\n#endif\n");
            ShaderPreprocessorGraph Read(ShaderInputQuery query) => ShaderPreprocessorGraph.AnalyzeCached(source,
                (_, _) => Array.Empty<ShaderPreprocessorGraph.Source>(), query, keys, null, null, null);
            var absent = ShaderInputQuery.Uniforms(new[] { "OPTION", "_Missing" });
            var present = ShaderInputQuery.Uniforms(new[] { "_Visible" });
            var first = Read(absent);
            Assert.IsNull(first.Issue);
            Assert.IsTrue(first.DependsOn("OPTION"));
            Assert.IsTrue(first.InputAbsent);
            Assert.IsFalse(first.ForQuery(present).InputAbsent);
            Assert.IsFalse(Read(ShaderInputQuery.VertexId).InputAbsent);
            Assert.IsFalse(Read(present).InputAbsent);
            Assert.IsTrue(Read(absent).InputAbsent);
            Assert.IsTrue(first.InputAbsent);
            var projection = ShaderPreprocessorGraph.AnalyzeDeclarations(source, (_, _) =>
                Array.Empty<ShaderPreprocessorGraph.Source>(), present, keys);
            Assert.Throws<InvalidOperationException>(() => projection.ForQuery(absent));
        }

        [Test] public void CachedPreprocessingRevalidatesIncludeContentsAndResolution()
        {
            string id = "/" + Guid.NewGuid().ToString("N") + "/main.hlsl";
            var source = new ShaderPreprocessorGraph.Source(id, "#include \"input.hlsl\"\n");
            string header = "float ordinary;";
            bool second = false;
            ShaderPreprocessorGraph.Source[] Resolve(string origin, string include) => second
                ? new[] { new ShaderPreprocessorGraph.Source("/input.hlsl", header), new ShaderPreprocessorGraph.Source("/other/input.hlsl", "uint id : SV_VertexID;") }
                : new[] { new ShaderPreprocessorGraph.Source("/input.hlsl", header) };
            ShaderPreprocessorGraph Analyze() => ShaderPreprocessorGraph.AnalyzeCached(source, Resolve,
                ShaderInputQuery.VertexId, Array.Empty<string>(), null, null, null);
            Assert.That(Analyze().InputAbsent, Is.True); Assert.That(Analyze().InputAbsent, Is.True);
            header = "uint id : SV_VertexID;";
            Assert.That(Analyze().InputAbsent, Is.False);
            header = "float ordinary;"; Assert.That(Analyze().InputAbsent, Is.True);
            second = true;
            var expected = ShaderPreprocessorGraph.Analyze(source, Resolve, ShaderInputQuery.VertexId, Array.Empty<string>());
            var actual = Analyze(); Assert.That(actual.InputAbsent, Is.EqualTo(expected.InputAbsent));
            Assert.That(actual.Issue, Is.EqualTo(expected.Issue));
        }

        [Test] public void CompilerTraceReplaysRequestsAndCannotBypassExhaustedBudgets()
        {
            var trace = new ShaderCompileTrace(); int calls = 0;
            (D3DShaderInputs.Input[], string) Compile(string s, string e, ShaderType t)
            { calls++; return (new[] { new D3DShaderInputs.Input("ALTOQUERY", 0) }, null); }
            trace.Capture("source", "main", ShaderType.Vertex, Compile);
            using var data = new MemoryStream(); using var writer = new BinaryWriter(data, System.Text.Encoding.UTF8, true);
            trace.Write(writer); writer.Flush(); data.Position = 0;
            var loaded = ShaderCompileTrace.Read(new BinaryReader(data));
            Assert.That(loaded.Replay(Compile), Is.True); Assert.That(calls, Is.EqualTo(2));
            Assert.That(loaded.Replay((s, e, t) => (null, "budget exhausted")), Is.False);
            Assert.That(loaded.Replay((s, e, t) => (new[] { new D3DShaderInputs.Input("ALTOQUERY", 1) }, null)), Is.False);
        }

        [Test] public void CachedInputSlicesRemainIndependentAndReplayCurrentProbeResults()
        {
            if (D3DShaderInputs.CompilerFingerprint == null) Assert.Ignore("A stable native compiler identity is required for persistent input slices.");
            string id = "/" + Guid.NewGuid().ToString("N") + "/pass.hlsl";
            string source = "#line 1 \"" + id + "\"\nstruct V { float4 p:POSITION; uint value:SV_VertexID; };\n" +
                "float Consume(uint value, float gain) { return gain == 0 ? 0 : value * gain; }\n" +
                "float4 vert(V v):SV_POSITION { return v.p+Consume(v.value,0); }";
            bool budget = true, live = false; int probes = 0;
            (D3DShaderInputs.Input[], string) Compile(string s, string e, ShaderType t)
            { probes++; return budget ? (new[] { new D3DShaderInputs.Input("ALTOQUERY", live ? (byte)1 : (byte)0) }, null) : (null, "budget exhausted"); }
            ShaderInputUseSlice Run() => ShaderSliceFacts.Get(new ShaderInputVariantProof.Sample
                { SourceId = id, Original = source, Specialized = source }, ShaderInputQuery.VertexId, "vert", Compile);
            var first = Run(); Assert.That(first.Complete, Is.True, first.Issue); Assert.That(probes, Is.EqualTo(1));
            first.Names.Clear();
            var second = Run(); Assert.That(second.Complete, Is.True, second.Issue);
            Assert.That(second.Names, Does.Contain("Consume")); Assert.That(probes, Is.EqualTo(2));
            budget = false; Assert.That(Run().Complete, Is.False);
            budget = true; live = true; Assert.That(Run().Complete, Is.False);
            source = source.Replace("Consume(v.value,0)", "Consume(v.value,1)");
            Assert.That(Run().Complete, Is.False);
        }
    }
}
