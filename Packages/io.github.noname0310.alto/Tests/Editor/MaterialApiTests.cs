using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.Meshes;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void MaterialApiTestsCompareControllerOutputsBeforeSharingAnimatedBindings(bool same)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var material = Own(new Material(Fixture()));
            SkinnedMeshRenderer Make(string name)
            {
                var child = new GameObject(name);
                child.transform.SetParent(root.transform);
                var smr = child.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = mesh;
                smr.sharedMaterials = new[] { material, material };
                return smr;
            }
            var a = Make("A"); var b = Make("B");
            var clip = Own(new AnimationClip());
            void Curve(string name, float end) => AnimationUtility.SetEditorCurve(clip,
                EditorCurveBinding.FloatCurve(name, typeof(SkinnedMeshRenderer), "material._Power"),
                AnimationCurve.Linear(0,0,1,end));
            Curve("A",1);
            Curve("B",same ? 1 : .7f);
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Light");
            var machine = Own(controller.layers[0].stateMachine);
            Own(machine.AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, null, BuildTarget.StandaloneWindows64);
            var view = new AvatarMaterialAnalysis(inputs);
            Assert.That(view.Input(a, "_Power"), Is.EqualTo(MaterialInputKind.Animated).Or.EqualTo(MaterialInputKind.FullyDriven));
            Assert.That(view.Input(b, "_Power"), Is.EqualTo(view.Input(a,"_Power")));
            Assert.That(view.HaveEquivalentBindings(a, b, "_Power"), Is.EqualTo(same));
            Assert.That(view.HaveEquivalentBindings(a, b, "_Face"), Is.False);
            Assert.That(view.MayControlRenderState(material,"_Face"), Is.True);
            Assert.That(view.TryGetConstant(a,material,"_Power",out _),Is.False);
            Assert.That(view.Consumers(material), Is.EquivalentTo(new Renderer[] { a, b }));
            view.Close();
            Assert.Throws<ObjectDisposedException>(() => view.Input(a, "_Power"));
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public void DrawSpecializesOnlyTheInvariantInputsOfItsConsumers(bool enabled, bool animated)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires desktop shaders.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var shader = Fixture(Source.Replace("float _Power;", "float _Power;\n    float _Face;"));
            var first = Own(new Material(shader));
            first.SetTexture("_MaskTex", Image(8, 19));
            first.SetFloat("_Power", .375f);
            var second = Own(new Material(first));
            second.SetVector("_TintVector", new Vector4(.75f, .5f, .25f, 1f));
            var renderer = root.AddComponent<MeshRenderer>();
            var filter = root.AddComponent<MeshFilter>(); filter.sharedMesh = mesh;
            renderer.sharedMaterials = new[] { first, second };
            var other = new GameObject("Other");
            other.transform.SetParent(root.transform);
            var third = Own(new Material(first));
            third.SetFloat("_Power", .625f);
            other.AddComponent<MeshRenderer>().sharedMaterial = third;
            other.AddComponent<MeshFilter>().sharedMesh = mesh;
            var before = Pixels(mesh, false, first, second);
            var inputs = Observe(root);
            if (animated) inputs.Inputs(renderer).Properties.Add("_Power");
            inputs.DrawConstants = new SharedShaderConstants.DrawInputs(inputs.Index, r => enabled && r == renderer);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(inputs, MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, x => Own(x), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(ShaderBuildSource.TryRead(renderer.sharedMaterial.shader, out var text, out _), Is.True);
            Assert.That(text.Contains("_Power = "), Is.EqualTo(enabled && !animated), renderer.sharedMaterial.shader.name);
            Assert.That(text.Contains("float _Face;"), Is.True);
            Assert.That(third.shader, Is.SameAs(shader));
            Assert.That(Pixels(filter.sharedMesh, false, renderer.sharedMaterials).AsSpan().SequenceEqual(before), Is.True);
        }

        [TestCase(1, 0, 1)]
        [TestCase(8, 65536, 3)]
        [TestCase(32, 0, 8)]
        [TestCase(32, 16384, 8)]
        [TestCase(24, 32768, 12)]
        [TestCase(32, 65536, 16)]
        [TestCase(128, 131072, 16)]
        public void DrawCompilerReservesCapacityForTheEditor(int cores, int memoryMiB, int expected)
        {
            Assert.That(D3DVariantChecks.WorkerLimit(cores, memoryMiB), Is.EqualTo(expected));
        }

        [Test]
        public void NativeRejectionPrecedesLaterProofFailureAndDoesNotConfirmLayout()
        {
            var confirmed = new HashSet<(UnityEngine.Rendering.GraphicsTier, string)>();
            var tier = UnityEngine.Rendering.GraphicsTier.Tier1;
            var native = new List<string>();
            using var checks = new D3DVariantChecks((names, _) =>
            {
                native.Add(names[0]);
                if (names[0] == "second") throw new MaterialDrawLimitException("second");
            }, text => text, 4, confirmed);
            checks.Enqueue("ok", new[] { "first" }, tier);
            checks.Enqueue("overflow", new[] { "second" }, tier);
            checks.Enqueue("bad", new[] { "third" }, tier,
                text => throw new InvalidOperationException("later proof"));
            Assert.That(Assert.Throws<MaterialDrawLimitException>(checks.Finish).Message, Is.EqualTo("second"));
            CollectionAssert.AreEqual(new[] { "first", "second" }, native);
            CollectionAssert.AreEquivalent(new[] { (tier, "ok") }, confirmed);
        }

        [Test]
        public void DeferredChecksDoNotRepeatConfirmedLayoutsOrForgetUnknownOnes()
        {
            var confirmed = new HashSet<(UnityEngine.Rendering.GraphicsTier, string)>();
            var a = UnityEngine.Rendering.GraphicsTier.Tier1;
            var b = UnityEngine.Rendering.GraphicsTier.Tier2;
            var native = new List<string>();
            using var checks = new D3DVariantChecks((keys, _) => native.Add(keys[0]),
                code => code == "unavailable" ? null : code, 16, confirmed);
            for (int i = 0; i < 64; i++)
                checks.Enqueue(i % 7 == 6 ? "unavailable" : "same", new[] { i.ToString() }, i < 32 ? a : b);
            checks.Finish();
            CollectionAssert.AreEqual(new[] { "0", "6", "13", "20", "27", "32", "34", "41", "48", "55", "62" }, native);
            CollectionAssert.AreEquivalent(new[] { (a, "same"), (b, "same") }, confirmed);
        }

        [Test]
        public void IdenticalGeneratedProgramsStillRequireIndependentOriginalProofs()
        {
            int calls = 0;
            var native = new List<string>();
            var tier = UnityEngine.Rendering.GraphicsTier.Tier1;
            using var checks = new D3DVariantChecks((names, _) => native.Add(names[0]), code =>
            {
                System.Threading.Interlocked.Increment(ref calls);
                return "layout";
            });
            checks.Enqueue("copy", new[] { "first" }, tier, text => text);
            checks.Finish();
            checks.Enqueue("copy", new[] { "changed" }, tier, text => text + "x");
            checks.Finish();
            checks.Enqueue("copy", new[] { "invalid" }, tier, text => throw new InvalidOperationException("mismatch"));
            Assert.That(Assert.Throws<InvalidOperationException>(checks.Finish).Message, Is.EqualTo("mismatch"));
            Assert.That(calls, Is.EqualTo(2));
            CollectionAssert.AreEqual(new[] { "first" }, native);
        }

        [Test]
        public void ProofFailureCannotBeAcceptedByCompilerFallback()
        {
            int fallback = 0, compiled = 0;
            var checks = new D3DVariantChecks((_, __) => fallback++, code =>
            {
                System.Threading.Interlocked.Increment(ref compiled);
                return code;
            }, 3);
            using (checks)
            {
                foreach (string text in new[] { "first", "second", "third" })
                    checks.Enqueue(text, Array.Empty<string>(), UnityEngine.Rendering.GraphicsTier.Tier1,
                        code => throw new InvalidOperationException(code));
                Assert.That(Assert.Throws<InvalidOperationException>(checks.Finish).Message, Is.EqualTo("first"));
            }
            Assert.That(compiled, Is.Zero);
            Assert.That(fallback, Is.Zero);
        }

        [TestCase("#pragma warning(disable: 4711)\nfloat f=1.2e3;\n%:pragma warning(push)")]
        [TestCase("#pragma pack_matrix(row_major)\n// a\nfloat4 v[4];\r\nuint w = u<<=3;")]
        [TestCase("float4 color = a.xyzw /* comment */ + x; //tail\n#define s hlsl")]
        [TestCase("float3 w = m\\\nul(a,b); #pragma warning(once:4032)\n")]
        [TestCase("#line 10 \"path\"\n%:%: :: <: :> <% %> << >> >>= != .25 0xAA ##")]
        public void CompactProofSpellingsKeepTheFullPreprocessorTokenStream(string text)
        {
            string normalized = ShaderConstantInputs.Normalize(text);
            var before = PpLexer.Lex(ShaderConstantInputs.WithoutDiagnosticPragmas(normalized))
                .Where(t => t.Kind != PpTokenKind.Newline).Select(t => t.Text).ToArray();
            CollectionAssert.AreEqual(before, MaterialRowShader.LinkedProof.Tokens(normalized));
        }

        [Test]
        public void AlternativeMacroReferencesCannotLoseAChannel()
        {
            const string read = "_MaskTex.Sample(sampler_MaskTex, input.uv).r";
            string code = Source.Replace("Texture2D _MaskTex;",
                    "Texture2D _MaskTex;\n#define PICK(t, r) t.Sample(sampler_MaskTex, input.uv).r\n")
                .Replace(read, "PICK(_MaskTex, a)");
            var program = new MaterialProgramSource(Fixture(code));
            var proof = new ShaderPropertyUsage.Proof();
            proof.Tokens.Add("_MaskTex");
            ShaderPropertyUsage.ScanPasting("#define JOIN(t,s) t ## s", proof);
            Assert.That(proof.MayPasteName("_MaskTex"), Is.False);
            Assert.That(new TextureSamplingAnalysis(program, proof).Channels("_MaskTex"), Is.EqualTo(TextureChannels.All));

            program = new MaterialProgramSource(Fixture(Source));
            Assert.That(new TextureSamplingAnalysis(program, proof).Channels("_MaskTex"), Is.EqualTo(TextureChannels.Red));
            proof.Tokens.UnionWith(new[] { "_Mask", "Tex" });
            Assert.That(proof.MayPasteName("_MaskTex"), Is.True);
            Assert.That(new TextureSamplingAnalysis(program, proof).Reads("_MaskTex"), Is.EqualTo(TextureSampling.Unknown));
        }

        [TestCase("_TexelSize")]
        [TestCase("_HDR")]
        [TestCase("_MipInfo")]
        [TestCase("_StreamingMipmaps")]
        public void SamplingPreservesSynthesizedTextureMetadata(string suffix)
        {
            var proof = new ShaderPropertyUsage.Proof();
            proof.Tokens.UnionWith(new[] { "_MaskTex", suffix });
            ShaderPropertyUsage.ScanPasting("#define JOIN(t,s) t ## s", proof);
            Assert.That(proof.MayPasteName("_MaskTex"), Is.False);
            var program = new MaterialProgramSource(Fixture(Source));
            Assert.That(new TextureSamplingAnalysis(program, proof).Reads("_MaskTex"), Is.EqualTo(TextureSampling.Unknown));
        }

        [TestCase("t.Sample(s,uv)", ".ba", TextureChannels.Blue | TextureChannels.Alpha)]
        [TestCase("t.Sample(s,uv).zyxw", ".r", TextureChannels.All)]
        [TestCase("t.Sample(s,uv).wwww", ".g", TextureChannels.Alpha)]
        [TestCase("t.Sample(s,uv).rg", ".x", TextureChannels.Red | TextureChannels.Green)]
        [TestCase("float4(t.Sample(s,uv).w,t.Sample(s,uv).r,0,1)", ".xy", TextureChannels.Alpha | TextureChannels.Red)]
        public void SampleProjectionDoesNotPushSwizzlesThroughChannelMixing(string expression, string selection, TextureChannels expected)
        {
            string code = Source.Replace("Texture2D _MaskTex;", "Texture2D _MaskTex;\n#define ROUTE(t,s,uv) " + expression + "\n")
                .Replace("_MaskTex.Sample(sampler_MaskTex, input.uv).r",
                    "length(ROUTE(_MaskTex,sampler_MaskTex,input.uv)" + selection + ")");
            var analysis = new TextureSamplingAnalysis(new MaterialProgramSource(Fixture(code)));
            Assert.That(analysis.Channels("_MaskTex"), Is.EqualTo(expected));
        }

        private sealed class ShareTestProcessor : MaterialOutputProcessor
        {
            internal Action<AvatarMaterialAnalysis, MaterialTextureReplacements> Plan;
            internal Texture2D Kept;
            internal Func<MaterialTextureUse, Texture2D, bool> AllowStorage;
            public override bool AllowsTextureStorageChange(MaterialTextureUse input, Texture2D replacement) =>
                AllowStorage?.Invoke(input, replacement) ?? true;
            public override bool PreserveTexture(Texture2D texture) => texture == Kept;
            public override void OptimizeTextures(AvatarMaterialAnalysis view, MaterialTextureReplacements changes) => Plan(view, changes);
        }

        [Test]
        public void OneConsumerCanVetoStorageCompactionBeforeEncoding()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");

            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var shader = Fixture();
            var first = Own(new Material(shader));
            var second = Own(new Material(shader));
            var original = Image(16, 7);
            first.SetTexture("_MaskTex", original);
            second.SetTexture("_MaskTex", original);
            renderer.sharedMaterials = new[] { first, second };
            var processor = new ShareTestProcessor();
            Material veto = second;
            int checkedUses = 0;
            processor.AllowStorage = (input, replacement) =>
            {
                Assert.That(input.Property, Is.EqualTo("_MaskTex"));
                Assert.That(input.Texture, Is.SameAs(original));
                Assert.That(replacement.format, Is.EqualTo(TextureFormat.R8));
                checkedUses++;
                return input.Material != veto;
            };
            int Apply() => TextureStorageOptimization.Apply(Observe(root), false, item => Own(item),
                new List<string>(), processor).Count;
            Assert.That(Apply(), Is.Zero);
            Assert.That(checkedUses, Is.Positive);
            Assert.That(renderer.sharedMaterials.All(m => m.GetTexture("_MaskTex") == original), Is.True);
            veto = null;
            checkedUses = 0;
            Assert.That(Apply(), Is.EqualTo(2));
            Assert.That(checkedUses, Is.EqualTo(2));
            var result = (Texture2D)renderer.sharedMaterial.GetTexture("_MaskTex");
            Assert.That(result.format, Is.EqualTo(TextureFormat.R8));
            Assert.That(renderer.sharedMaterials[1].GetTexture("_MaskTex"), Is.SameAs(result));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DifferentShadersCanShareOneTextureWithoutChangingEitherRenderState(bool create)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = mesh;
            var a = Own(new Material(Fixture()));
            var b = Own(new Material(Fixture(Source.Replace("_MaskTex", "_Gloss").Replace("input.uv).r", "input.uv).a"))));
            b.SetFloat("_Depth", 3);
            var first = Image(16, 6);
            var second = Image(16, 20);
            var other = Image(16, 73);
            a.SetTexture("_MaskTex", first);
            b.SetTexture("_Gloss", second);
            renderer.sharedMaterials = new[] { a, b };
            var processor = new ShareTestProcessor();
            var dest = create ? other : second;
            processor.Plan = (view, plan) =>
            {
                Assert.That(view.SampledChannels(a, "_MaskTex"), Is.EqualTo(TextureChannels.Red));
                Assert.That(view.SampledChannels(b, "_Gloss"), Is.EqualTo(TextureChannels.Alpha));
                processor.Kept = second;
                Assert.That(plan.TryReplaceAll(new[] { first, second }, dest), Is.False);
                Assert.That(plan.CanReplace(first), Is.True);
                processor.Kept = null;
                other.wrapModeU = TextureWrapMode.Mirror;
                Assert.That(plan.TryReplaceAll(new[] { first, second }, other), Is.False);
                other.wrapModeU = first.wrapModeU;
                Assert.That(plan.TryReplaceAll(new[] { first, second, first }, dest), Is.True);
                Assert.That(plan.TryReplace(first, other), Is.False);
                Assert.That(plan.TryReplace(second, other), Is.False);
            };
            var saved = new List<Object>();
            var changes = MaterialTextureReplacements.Apply(processor, Observe(root), o => saved.Add(Own(o)), null);
            Assert.That(changes.Count, Is.EqualTo(create ? 2 : 1));
            Assert.That(saved.OfType<Texture2D>().Count(), Is.EqualTo(create ? 1 : 0));
            Assert.That(renderer.sharedMaterials[0].GetTexture("_MaskTex"), Is.SameAs(dest));
            Assert.That(renderer.sharedMaterials[1].GetTexture("_Gloss"), Is.SameAs(dest));
            Assert.That(renderer.sharedMaterials[1].GetFloat("_Depth"), Is.EqualTo(3));
            Assert.That(a.GetTexture("_MaskTex"), Is.SameAs(first));
            Assert.That(b.GetTexture("_Gloss"), Is.SameAs(second));
        }

        [TestCase("direct", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("forward", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("later", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("laterMacro", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("laterDimensions", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("ambiguousPrefix", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("argumentExpansion", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("typed", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("parameter", TextureSampling.Filtered, TextureChannels.Blue)]
        [TestCase("explicit", TextureSampling.ExplicitMip, TextureChannels.All)]
        [TestCase("getSize", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("alternative", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("overload", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("returnSemantic", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("generatedBody", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("implicitCapture", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("renamedMethod", TextureSampling.Unknown, TextureChannels.All)]
        [TestCase("syntheticSize", TextureSampling.Unknown, TextureChannels.All)]
        public void MaterialApiTestsFollowTextureArgumentsAcrossSamplingHelpers(string example, TextureSampling expected,
            TextureChannels channels)
        {
            string helper = @"
                #define DECL_TEXTURE_ARG(t) Texture2D t
                #define FETCH(s,u) s.Sample(sampler_MaskTex, u).b
                float4 Fetch(Texture2D inputTex, float2 uv)
                {
                    return FETCH(inputTex, uv).xxxx;
                }
                ";
            string call = "Fetch(_MaskTex, input.uv)";
            if (example == "forward")
            {
                helper += "float4 More(Texture2D t, float2 uv) { return Fetch(t, uv); }\n";
                call = "More(_MaskTex, input.uv)";
            }
            if (example == "later" || example == "laterMacro" || example == "laterDimensions" || example == "ambiguousPrefix")
            {
                helper = helper.Replace("Texture2D inputTex, float2 uv", "float2 uv, in SamplerState samp, DECL_TEXTURE_ARG(inputTex)");
                call = "Fetch(float2(input.uv.x, input.uv.y), sampler_MaskTex, _MaskTex)";
                if (example == "laterMacro")
                {
                    helper += "#define READ_VALUE(u,t) Fetch(u, sampler##t, t)\n";
                    call = "READ_VALUE(float2(input.uv.x, input.uv.y), _MaskTex)";
                }
                if (example == "laterDimensions")
                    helper = helper.Replace("return FETCH", "uint w,h; inputTex.GetDimensions(w,h); return FETCH");
                if (example == "ambiguousPrefix")
                    helper = "#define FIRST float2 uv\n" + helper.Replace("float2 uv, in", "FIRST, in");
            }
            if (example == "argumentExpansion")
            {
                helper = @"Texture2D _Auxiliary;
                    #define FIRST input.uv, _Auxiliary
                    float4 Fetch(float2 uv, Texture2D low, Texture2D high)
                    {
                        return low.Sample(sampler_MaskTex,uv).xxxx + high.Load(int3(0,0,0));
                    }
                ";
                call = "Fetch(FIRST, _MaskTex)";
            }
            if (example == "typed") helper = helper.Replace("Texture2D inputTex", "DECL_TEXTURE_ARG(inputTex)");
            if (example == "parameter" || example == "syntheticSize")
            {
                string suffix = example == "parameter" ? "Angle" : "_TexelSize.x";
                helper += "float _MaskTexAngle;\nfloat4 _MaskTex_TexelSize;\n" +
                          "#define READ_VALUE(t,u) Fetch(t, u + t##" + suffix + ")\n";
                if (example == "parameter") helper = helper.Replace("float4 _MaskTex_TexelSize;", "");
                call = "READ_VALUE(_MaskTex, input.uv)";
            }
            if (example == "explicit")
                helper = helper.Replace("return FETCH(inputTex, uv).xxxx;",
                    "return inputTex.SampleLevel(sampler_MaskTex,uv,1);");
            if (example == "getSize")
                helper = helper.Replace("return FETCH", "uint w,h; inputTex.GetDimensions(w,h); return FETCH");
            if (example == "alternative")
                helper = helper.Replace("return FETCH", "#if defined(PROBE_FEATURE)\n" +
                    "return inputTex.Load(int3(0,0,0));\n#endif\nreturn FETCH");
            if (example == "overload")
                helper += "float4 Fetch(Texture2D t, float3 uv) {return t.Load(int3(uv));}\n";
            if (example == "returnSemantic")
                helper += "float4 Fetch(Texture2D t, float3 uv) : COLOR {return t.Load(int3(uv));}\n";
            if (example == "generatedBody")
                helper += "#define FETCH_BODY {return t.Load(int3(uv));}\nfloat4 Fetch(Texture2D t, float3 uv) FETCH_BODY\n";
            if (example == "implicitCapture")
                helper = "#define OTHER inputTex.Load(int3(0,0,0))\n" + helper.Replace("return FETCH", "return OTHER + FETCH");
            if (example == "renamedMethod")
            {
                helper += "#define DYNAMIC(t,Sample) t.Sample(sampler_MaskTex,input.uv)\n";
                call = "DYNAMIC(_MaskTex, Sample)";
            }
            var shader = Fixture(Source.Replace("    _Power (", "    _MaskTexAngle (\"Rotation\",Float) = 0\n    _Power (")
                .Replace("    Varyings vert", helper + "    Varyings vert")
                .Replace("_MaskTex.Sample(sampler_MaskTex, input.uv)", call));
            var source = new MaterialProgramSource(shader, linked: true);
            Assert.That(source.Issue, Is.Null);
            var analysis = new TextureSamplingAnalysis(source, shader: shader);
            Assert.That(analysis.Reads("_MaskTex"), Is.EqualTo(expected));
            Assert.That(analysis.Channels("_MaskTex"), Is.EqualTo(channels));
        }

        [TestCase("defineUse", TextureSampling.Filtered)]
        [TestCase("defineLoad", TextureSampling.Unknown)]
        [TestCase("methodRedirect", TextureSampling.Filtered)]
        [TestCase("unresolvedMethod", TextureSampling.Unknown)]
        [TestCase("plain", TextureSampling.Filtered)]
        [TestCase("nested", TextureSampling.Filtered)]
        [TestCase("sampleLevel", TextureSampling.ExplicitMip)]
        [TestCase("load", TextureSampling.Unknown)]
        [TestCase("alternativeLoad", TextureSampling.Unknown)]
        [TestCase("dimensions", TextureSampling.Unknown)]
        [TestCase("scale", TextureSampling.Filtered)]
        public void MaterialApiTestsTrackAddressingAndMacroAlternatives(string shape, TextureSampling expected)
        {
            const string normal = "_MaskTex.Sample(sampler_MaskTex, input.uv)";
            string code = Source;
            if (shape == "defineUse" || shape == "defineLoad")
            {
                string argument = shape == "defineUse" ? normal : "_MaskTex.Load(int3(2,3,0))";
                code = code.Replace(normal, "READ_MASK").Replace("float _Power;",
                    "float _Power;\n#define READ_MASK " + argument + "\n");
            }
            if (shape == "methodRedirect" || shape == "unresolvedMethod")
                code = code.Replace("float _Power;", "float _Power;\n#define Sample(s,u) " +
                    (shape == "methodRedirect" ? "SampleLevel(s,u,0)" : "Load(int3(1,2,0))") + "\n");
            if (shape == "sampleLevel") code = code.Replace(normal, "_MaskTex.SampleLevel(sampler_MaskTex, input.uv, 2)");
            if (shape == "load") code = code.Replace(normal, "_MaskTex.Load(int3(4,5,0))");
            if (shape == "dimensions" || shape == "scale")
                code = code.Replace("float _Power;", "float _Power; float4 _MaskTex_" + (shape == "scale" ? "ST" : "TexelSize") + ";");
            if (shape == "nested" || shape == "alternativeLoad")
            {
                string other = shape == "nested" ? "t.Sample(s,uv)" : "t.Load(int3(1,2,0))";
                code = code.Replace("Texture2D _MaskTex;", @"
                    #define DECL(t) Texture2D t
                    #define FETCH(t,s,uv) t.Sample(s,uv)
                    #ifdef PROBE_FEATURE
                        #define READ(t,s,uv) FETCH(t,s,uv)
                    #else
                        #define READ(t,s,uv) " + other + @"
                    #endif
                    DECL(_MaskTex);").Replace(normal, "READ(_MaskTex,sampler_MaskTex,input.uv)");
            }
            var shader = Fixture(code);
            var source = new MaterialProgramSource(shader);
            Assert.That(source.Issue, Is.Null);
            var analysis = new TextureSamplingAnalysis(source);
            Assert.That(analysis.Reads("_MaskTex"), Is.EqualTo(expected));
            Assert.That(analysis.Reads("_Missing"), Is.EqualTo(TextureSampling.Unknown));
            Assert.That(analysis.Channels("_Missing"), Is.EqualTo(TextureChannels.All));
            Assert.That(analysis.Channels("_MaskTex"), Is.EqualTo(
                expected == TextureSampling.Unknown || shape == "defineUse" ? TextureChannels.All : TextureChannels.Red));
        }

        [Test]
        public void MaterialApiTestsRetainUnrelatedTagsAndNormalizeInactiveEditorMetadataOnly()
        {
            var material = Own(new Material(Fixture()));
            var second = Own(new Material(material));
            second.SetFloat("_Power", .45f);
            material.SetOverrideTag("thry_rename_suffix","A");
            second.SetOverrideTag("thry_rename_suffix","B");
            var usage = new ShaderPropertyUsage();
            MaterialDrawContract Contract() => new(material, usage, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(Contract().TryAppend(second,out var why),Is.True,why);
            Assert.That(second.GetTag("thry_rename_suffix",false),Is.EqualTo("B"));
            second.SetOverrideTag("UnrelatedTag","DoNotIgnore");
            Assert.That(Contract().TryAppend(second,out _),Is.False);
        }

        private sealed class RowAdapter : MaterialOutputProcessor
        {
            internal bool Fail;
            internal string Companion;
            internal int Prepared;
            public override MaterialDrawEncoder GetDrawEncoder(AvatarMaterialAnalysis view, Renderer renderer) => new Encoder(this);
            public override void PrepareDraws(IReadOnlyList<MaterialDrawEncoding> plans) => Prepared += plans.Count;
            private sealed class Encoder : MaterialDrawEncoder
            {
                private readonly RowAdapter adapter;
                internal Encoder(RowAdapter adapter) { this.adapter = adapter; }
                public override bool CanEncode(Material material,string property) => property == "_MainTex" || property == adapter.Companion;
                public override IEnumerable<string> AdditionalTextures(IReadOnlyList<Material> materials,IReadOnlyList<string> encodedInputs)
                    => adapter.Companion == null ? Array.Empty<string>() : new[] {adapter.Companion, adapter.Companion};
                public override MaterialDrawEncoding Prepare(MaterialDrawRequest request)
                {
                    Assert.That(request.Rows, Is.EqualTo(new[] { 0, 1 }));
                    Assert.That(request.EncodedInputs, Is.EquivalentTo(adapter.Companion == null ?
                        new[] { "_MainTex" } : new[] { "_MainTex", adapter.Companion }));
                    return new Plan(adapter);
                }
            }
            private sealed class Plan : MaterialDrawEncoding
            {
                private readonly RowAdapter adapter;
                internal Plan(RowAdapter adapter) { this.adapter = adapter; }
                public override bool RemapPrimaryUv => true;
                public override Vector2 MapUv(int row, Vector2 original) => new Vector2(.5f * row,.25f) + original*.2f;
                public override void Apply(Material output, Action<Object> save)
                {
                    if (adapter.Fail) throw new InvalidOperationException("adapter declined");
                    output.SetTexture("_MainTex",Texture2D.whiteTexture);
                    if (adapter.Companion != null) output.SetTexture(adapter.Companion,null);
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        [TestCase(false, "_MaskTex")]
        [TestCase(true, "_MaskTex")]
        public void MaterialApiTestsEncodedSurfaceRoundTripsAndRollsBackFailedPlans(bool fail, string companion = null)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var filter = root.AddComponent<MeshFilter>();
            var mesh = filter.sharedMesh = TwoQuads();
            var renderer = root.AddComponent<MeshRenderer>();
            string text = Source.Replace("_MaskTex","_ProbeTex").Replace("_MainTex","_MaskTex").Replace("_ProbeTex","_MainTex");
            if (companion != null)
                text = text.Replace("float _Power;", "float _Power; Texture2D _MaskTex; SamplerState sampler_MaskTex;")
                    .Replace("return _Power *", "return _MaskTex.Sample(sampler_MaskTex, input.uv).g * _Power *");
            var shader = Fixture(text);
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            var left = Image(8,23); var right = Image(8,76);
            a.SetTexture("_MainTex",left); b.SetTexture("_MainTex",right);
            if (companion != null)
            {
                var mask = Image(8,89);
                a.SetTexture(companion,mask); b.SetTexture(companion,mask);
            }
            renderer.sharedMaterials = new[] { a,b };
            var before = Pixels(mesh,false,a,b);
            var log = new List<string>();
            var adapter = new RowAdapter { Fail = fail, Companion = companion };
            var changes = MaterialDrawOptimization.Apply(Observe(root),MaterialMergeStrategy.MinimizeMaterialSlots,null,null,
                o => Own(o),log,adapter);
            Assert.That(adapter.Prepared, Is.EqualTo(1),string.Join("\n",log));
            Assert.That(changes.Count,Is.EqualTo(fail ? 0 : 1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length,Is.EqualTo(fail ? 2 : 1));
            if (!fail)
            {
                Assert.That(renderer.sharedMaterial.GetTexture("_MainTex"),Is.SameAs(Texture2D.whiteTexture));
                if (companion != null) Assert.That(renderer.sharedMaterial.GetTexture(companion), Is.Null);
                Assert.That(filter.sharedMesh.uv.SequenceEqual(mesh.uv),Is.False);
            }
            else Assert.That(filter.sharedMesh,Is.SameAs(mesh));
            Assert.That(Pixels(filter.sharedMesh,false,renderer.sharedMaterials).AsSpan().SequenceEqual(before), Is.True);
            Assert.That(a.GetTexture("_MainTex"),Is.SameAs(left));
            Assert.That(b.GetTexture("_MainTex"),Is.SameAs(right));
        }
        [TestCase(false, false, -1)]
        [TestCase(true, false, -1)]
        [TestCase(false, true, -1)]
        [TestCase(true, true, -1)]
        [TestCase(true, true, 0)]
        [TestCase(true, true, 1)]
        [TestCase(true, true, 2)]
        [TestCase(true, true, 3)]
        [TestCase(false, true, 3)]
        [TestCase(true, true, 0, false)]
        [TestCase(true, true, 1, false)]
        [TestCase(true, true, 2, false)]
        [TestCase(true, true, 3, false)]
        public void MaterialApiTestsUseExactFloatColorAndPreserveMacros(bool feature, bool jointPalette, int gradient,
            bool linked = true)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = linked
                ? LinkedShader("READ_MASK", "\n#define READ_MASK SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r\n",
                    albedo: true, readColorUv: true)
                : Fixture(Source.Replace("_MaskTex", "_ProbeTex").Replace("_MainTex","_MaskTex").Replace("_ProbeTex","_MainTex")
                    .Replace("struct Attributes {", "struct Attributes { float4 tint : COLOR;")
                    .Replace("o.uv = input.uv;", "o.uv = input.uv + input.tint.rg * .173 + input.tint.ba * .29;"));
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            if (gradient < 0)
                mesh.colors = Enumerable.Range(0, 8).Select(i => new Color(
                    jointPalette ? i / 17f : i < 4 ? .125f : -.25f,
                    jointPalette ? (i % 3) * .225f : i < 4 ? .525f : .625f,
                    i / 9f, i % 2 == 0 ? .25f : .75f)).ToArray();
            else
            {
                // 24 distinct values in one arbitrary channel exceed the
                // palette limit. The other three must be exactly recoverable.
                var xyz = mesh.vertices;
                var uv = mesh.uv;
                var triangles = new[] { mesh.GetTriangles(0), mesh.GetTriangles(1) };
                mesh.vertices = Enumerable.Range(0,24).Select(i =>
                    new Vector3(xyz[i%8].x, (xyz[i%8].y + 2 * (i/8) - 2) / 3, .5f)).ToArray();
                mesh.uv = Enumerable.Range(0,24).Select(i => uv[i%8]).ToArray();
                mesh.colors = Enumerable.Range(0,24).Select(i =>
                {
                    var c = new Color((i % 3) * .25f, .5f, (i % 2) * .5f, (i % 4) * .125f);
                    c[gradient] = (i + 1) / 31f;
                    return c;
                }).ToArray();
                for (int row = 0; row < 2; row++)
                    mesh.SetTriangles(Enumerable.Range(0,3).SelectMany(j => triangles[row].Select(i => i + 8*j)).ToArray(), row);
            }
            var a = Own(new Material(shader));
            if (feature) a.EnableKeyword("PROBE_FEATURE");
            var b = Own(new Material(a));
            a.SetTexture("_MainTex", Image(16, 75));
            b.SetTexture("_MainTex", Image(32, 135));
            renderer.sharedMaterials = new[] { a, b };
            var reference = Pixels(mesh, false, a, b);
            var adapter = new RowAdapter();
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log, adapter);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1));
            var colors = renderer.sharedMesh.colors;
            for (int i = 0; i < colors.Length; i++)
            {
                if (gradient >= 0) Assert.That(colors[i][gradient], Is.EqualTo(mesh.colors[i][gradient]));
                int u = gradient == 0 ? 1 : 0, v = gradient == 0 || gradient == 1 ? 2 : 1;
                Assert.That(new Vector2(colors[i][u], colors[i][v]), Is.EqualTo(mesh.uv[i]));
            }
            CollectionAssert.AreEqual(reference, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void MaterialApiTestsExpandedPaletteRestoresEveryVertexAndSample(bool normalized, bool readColors)
        {
            RequireD3D();
            var shader = LinkedShader("READ_MASK", "\n#define READ_MASK SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r\n",
                albedo: true, readColorUv: true);
            var root = Own(new GameObject("Expanded palette"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var xyz = mesh.vertices;
            var uv = mesh.uv;
            var triangles = new[] { mesh.GetTriangles(0), mesh.GetTriangles(1) };
            mesh.vertices = Enumerable.Range(0, 64).Select(i =>
                new Vector3(xyz[i%8].x, (xyz[i%8].y + 2 * (i/8) - 7) / 8, .5f)).ToArray();
            mesh.uv = Enumerable.Range(0, 64).Select(i => uv[i%8]).ToArray();
            for (int row = 0; row < 2; row++)
                mesh.SetTriangles(Enumerable.Range(0,8).SelectMany(j => triangles[row].Select(i => i + 8*j)).ToArray(), row);
            if (normalized) mesh.colors32 = Enumerable.Range(0, 64).Select(i =>
                new Color32((byte)(2*i), (byte)(255-i), (byte)(i+42), 255)).ToArray();
            else mesh.colors = Enumerable.Range(0, 64).Select(i =>
                new Color(i / 211f, i / 113f, i / 67f, 1)).ToArray();
            var a = Own(new Material(shader));
            if (readColors) a.EnableKeyword("PROBE_FEATURE");
            var b = Own(new Material(a));
            a.SetTexture("_MainTex", Image(16, 75));
            b.SetTexture("_MainTex", Image(32, 135));
            renderer.sharedMaterials = new[] { a, b };
            var reference = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log, new RowAdapter());
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1));
            var colors = renderer.sharedMesh.colors;
            var original = mesh.uv;
            for (int i = 0; i < colors.Length; i++)
                Assert.That(new Vector2(colors[i].r, colors[i].g), Is.EqualTo(original[i]));
            CollectionAssert.AreEqual(reference, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void MaterialApiTestsRestoreAbsentColorAcrossAllLinkedEntries(bool readColor, bool readSparseUv)
        {
            RequireD3D();
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r",
                albedo: true, readColorUv: true, readSparseUv: readSparseUv);
            var root = Own(new GameObject("Full UV layout"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            // TEXCOORD7 is either already stored or absent and observed through
            // a keyword. In both cases the authored UV must survive the merge.
            for (int k = 1; k < (readSparseUv ? 7 : 8); k++)
                mesh.SetUVs(k, mesh.uv.Select(v => k * v).ToArray());
            var a = Own(new Material(shader));
            if (readColor) a.EnableKeyword("PROBE_FEATURE");
            var b = Own(new Material(a));
            a.SetTexture("_MainTex", Image(16, 75));
            b.SetTexture("_MainTex", Image(32, 135));
            renderer.sharedMaterials = new[] { a, b };
            var before = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log, new RowAdapter());
            Assert.AreEqual(1, result.Count, string.Join("\n", log));
            Assert.AreEqual(1, renderer.sharedMaterials.Length);
            Assert.IsFalse(mesh.HasVertexAttribute(VertexAttribute.Color));
            Assert.AreEqual(VertexAttributeFormat.Float32, renderer.sharedMesh.GetVertexAttributeFormat(VertexAttribute.Color));
            CollectionAssert.AreEqual(before, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void MaterialApiTestsRestoreAbsentAndUnchangedSlotsAfterColorExpansion(int fractionalLane)
        {
            RequireD3D();
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r",
                albedo: true, readColorUv: true);
            var root = Own(new GameObject("Partial color expansion"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            mesh.subMeshCount = 3;
            mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
            mesh.SetTriangles(new[] { 0, 2, 3 }, 2);
            for (int i = 1; i < 8; ++i) mesh.SetUVs(i, mesh.uv);
            var colors = Enumerable.Repeat(new Color32(0, 255, 0, 255), mesh.vertexCount).ToArray();
            colors[1] = new Color32(65, 100, 222, 48);
            if (fractionalLane >= 0) colors[2][fractionalLane] = 128;
            mesh.colors32 = colors;
            var a = Own(new Material(shader));
            a.EnableKeyword("PROBE_FEATURE");
            var b = Own(new Material(a));
            var other = Own(new Material(LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r", readColorUv: true)));
            other.EnableKeyword("PROBE_FEATURE");
            a.SetTexture("_MainTex", Image(16, 75));
            b.SetTexture("_MainTex", Image(32, 135));
            other.SetTexture("_MaskTex", Image(32, 157));
            renderer.sharedMaterials = new[] { a, b, other };
            var before = Pixels(mesh, false, renderer.sharedMaterials);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log, new RowAdapter());
            bool allowed = fractionalLane < 0;
            Assert.AreEqual(allowed ? 1 : 0, result.Count, string.Join("\n", log));
            Assert.AreEqual(allowed ? 2 : 3, renderer.sharedMaterials.Length);
            Assert.AreEqual(other, renderer.sharedMaterials.Last());
            Assert.AreEqual(allowed ? VertexAttributeFormat.Float32 : VertexAttributeFormat.UNorm8,
                renderer.sharedMesh.GetVertexAttributeFormat(VertexAttribute.Color));
            CollectionAssert.AreEqual(before, Pixels(renderer.sharedMesh, false, renderer.sharedMaterials));
        }

        [Test]
        public void MaterialApiTestsRequireExactEncodingAndExplicitPermissionForColorPalettes()
        {
            var mesh = TwoQuads();
            var a = Own(new Material(Fixture(Source)));
            var b = Own(new Material(a));
            bool Allowed(bool palette = false) => MaterialRowMesh.TryColorUv(mesh, mesh.colors, new List<int> {0, 1},
                new[] {a,b}, new List<Material> {a,b}, palette).ColorUv;
            mesh.colors32 = Enumerable.Repeat(new Color32(255,0,0,128), 8).ToArray();
            Assert.That(Allowed(), Is.False);
            Assert.That(Allowed(true), Is.False);
            mesh.colors = Enumerable.Range(0,8).Select(i => new Color(1f, i / 16f, .5f, .25f)).ToArray();
            Assert.That(Allowed(), Is.False);
            Assert.That(Allowed(true), Is.True);
            var invalid = mesh.colors;
            invalid[7].r = float.NaN;
            mesh.colors = invalid;
            Assert.That(Allowed(true), Is.False);
            mesh.Clear();
            mesh.vertices = new Vector3[18];
            mesh.uv = new Vector2[18];
            mesh.subMeshCount = 2;
            mesh.SetTriangles(Enumerable.Range(0, 9).ToArray(), 0);
            mesh.SetTriangles(Enumerable.Range(9, 9).ToArray(), 1);
            mesh.colors = Enumerable.Range(0, 18).Select(i => new Color(i / 32f, 1, 0, 1)).ToArray();
            Assert.That(Allowed(true), Is.True);
            mesh.colors = Enumerable.Range(0, 18).Select(i => new Color(i / 32f, 1, 0, i / 16f)).ToArray();
            Assert.That(Allowed(true), Is.False);
        }
        [TestCase("uint")]
        [TestCase("int")]
        public void MaterialApiTestsRetainTypedMacroDeclarations(string hlslType)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = LinkedShader("SAMPLE(_MaskTex,sampler_MaskTex,input.uv).r", scalarType: hlslType);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader));
            a.SetFloat("_Power", 0);
            a.SetTexture("_MaskTex", Image(32, 19));
            var b = Own(new Material(a));
            b.SetFloat("_Power", 1);
            renderer.sharedMaterials = new[] { a,b };
            var expected = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root),MaterialMergeStrategy.MinimizeMaterialSlots,
                settings,null, o => Own(o),log);
            Assert.That(changes.Count, Is.EqualTo(1),string.Join("\n",log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }
        [TestCase("float4 m = t.Sample(s,uv); m.x *= saturate(m.z); return m;", true)]
        [TestCase("float a,b; sincos(uv.x,a,b); return t.Sample(s,uv) * a;", true)]
        [TestCase("float y; GetValue(uv.x,y); return t.Sample(s,uv) * y;", true)]
        [TestCase("float y=0; y=InOut(y); return t.Sample(s,uv) * y;", true)]
        [TestCase("float y; GetValue(uv.x,y); GetValue(y,g); return t.Sample(s,uv);", false)]
        [TestCase("clip(uv.x); return t.Sample(s,uv);", false)]
        [TestCase("if (uv.x < .2) discard; return t.Sample(s,uv);", false)]
        [TestCase("g = uv.x; return t.Sample(s,uv);", false)]
        [TestCase("return t.Sample(s,uv) * Helper(uv.x);", false)]
        [TestCase("return t.Sample(s,uv) * InOut(uv.x);", false)]
        [TestCase("float a; sincos(uv.x,a,g); return t.Sample(s,uv);", false)]
        [TestCase("return t.Load(int3(0,0,0));", false)]
        [TestCase("return t.Sample(s,uv,int2(0,0));", false)]
        [TestCase("static float f = 1; f+=1; return f;", false)]
        public void OnlyReplicateVerifiedReadOnlyTextureFunctions(string operation, bool safe)
        {
            string code = @"static float g;
                float Helper(float x) { g += x; return g; }
                float InOut(inout float value) { value *= value; return value; }
                void Inner(float x, out float result) { result = 1 - x; }
                void GetValue(float x, out float result) { Inner(x,result); }
                float4 Fetch(Texture2D t, SamplerState s, float2 uv) { " + operation + " }";
            var proof = new TextureFunctionProof(code);
            if (safe) Assert.DoesNotThrow(() => proof.Verify("Fetch",3));
            else Assert.Throws<PpException>(() => proof.Verify("Fetch",3));
        }

        [TestCase("float2 Scale(float2 uv, float y) { return uv * y; }", true)]
        [TestCase("float2 Scale(float2 uv) { discard; return uv; }", true)]
        [TestCase("float2 Scale(inout float2 uv, float y) { uv *= y; return uv; }", false)]
        [TestCase("float2 Scale(float2 uv, float y) { discard; return uv; }", false)]
        [TestCase("float2 Scale(float2 uv, float y) { return Store(uv); }", false)]
        [TestCase("float2 Scale(float2 uv, float y) { float b; sincos(y,b,g); return uv; }", false)]
        public void SampleArgumentsCheckEveryMatchingValueOverload(string other, bool allowed)
        {
            var p = new TextureFunctionProof(@"
                static float g;
                float2 Store(float2 uv) { g += uv.x; return uv; }
                float2 Scale(float2 uv, float2 offset) { float t, c; sincos(uv.x,t,c); return offset + float2(t,c); }
                " + other);
            if (allowed) Assert.DoesNotThrow(() => p.VerifyValue("Scale", 2));
            else
            {
                Assert.Throws<PpException>(() => p.VerifyValue("Scale", 2));
                Assert.Throws<PpException>(() => p.VerifyValue("Scale", 2));
            }
        }

        [Test]
        public void CheckOutputArgumentsEvenForPreviouslyVisitedFunctions()
        {
            var p = new TextureFunctionProof(@"
                float2 Move(inout float2 v) { v += .1; return v; }
                float2 Shift(float2 uv) { float2 copy = uv; return Move(copy); }");
            Assert.DoesNotThrow(() => p.VerifyValue("Shift", 1));
            Assert.Throws<PpException>(() => p.VerifyValue("Move", 1));
            Assert.Throws<PpException>(() => p.VerifyValue("Move", 2));
        }

        [Test]
        public void TextureSignaturesRequireOneDirectInputAndAnExactReturnWidth()
        {
            var p = new TextureFunctionProof(@"
                float3 Direct(float2 uv, SamplerState s, Texture2D t) { return t.Sample(s,uv).rgb; }
                float2 Writes(out float2 uv, SamplerState s, Texture2D t) { uv=0; return t.Sample(s,uv).rg; }
                float Two(float2 uv, Texture2D x, Texture2D t, SamplerState s) { return t.Sample(s,uv).a; }
                uint Unknown(float2 uv, SamplerState s, Texture2D t) { return 1; }");
            Assert.That(p.Verify("Direct", 3, 2), Is.EqualTo("float3"));
            Assert.Throws<PpException>(() => p.Verify("Direct", 3, 0));
            Assert.Throws<PpException>(() => p.Verify("Writes", 3, 2));
            Assert.Throws<PpException>(() => p.Verify("Two", 4, 2));
            Assert.Throws<PpException>(() => p.Verify("Unknown", 3, 2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MaterialApiTestsReplicateOnlyEffectFreeTextureHelpers(bool discard)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            string code = @"
                float Shift(float x) { return x * .25; }
                float Shift(float x,float y) { return x * y; }
                float4 FetchImage(Texture2D t, SamplerState samplerState, float2 coords) {
                    float a, b;
                    sincos(coords.x, a, b);
                    " + (discard ? "if (coords.y < .5) discard;" : "") + @"
                    float2 transformed = coords;
                    transformed.x += Shift(a, .125);
                    return t.Sample(samplerState, transformed);
                }
                ";
            var shader = LinkedShader("FetchImage(_MaskTex,sampler_MaskTex,input.uv).r",code);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(32, 85));
            b.SetTexture("_MaskTex", Image(32, 91));
            renderer.sharedMaterials = new[] { a,b };
            var expected = Pixels(mesh, false, a, b);
            var log = new List<string>();
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var changes = MaterialDrawOptimization.Apply(Observe(root),MaterialMergeStrategy.MinimizeMaterialSlots,
                settings,null,o => Own(o),log);
            Assert.That(changes.Count, Is.EqualTo(discard ? 0 : 1), string.Join("\n",log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterials));
        }

        [Test]
        public void HistoricalMaterialPropertyIsNotAReaderOnTheCurrentShader()
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(Fixture(Source.Replace("_MaskTex","_OldMask"))));
            var texture = Image(16, 61);
            a.SetTexture("_OldMask", texture);
            a.shader = Fixture();
            renderer.sharedMaterials = new[] { a, a };
            var view = new AvatarMaterialAnalysis(Observe(root));
            Assert.That(a.shader.FindPropertyIndex("_OldMask"), Is.LessThan(0));
            Assert.That(view.Sampling(a,"_OldMask"), Is.EqualTo(TextureSampling.Unknown));
            Assert.That(view.SampledChannels(a,"_OldMask"), Is.EqualTo(TextureChannels.All));
            Assert.That(view.MayChangeTexture(a,"_OldMask"), Is.True);
            Assert.That(new MaterialTextureReplacements(view,null).CanReplace(texture), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MaterialApiTestsIncludeMainTextureAttributesInFallbackChecks(bool hidden)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var material = Own(new Material(Fixture(Source.Replace("_MaskTex (", "[MainTexture] _MaskTex ("))));
            if (hidden) material.SetOverrideTag("VRCFallback", "Hidden");
            material.SetTexture("_MaskTex", Image(16, 35));
            renderer.sharedMaterials = new[] { material, material };
            var view = new AvatarMaterialAnalysis(Observe(root));
            Assert.That(view.MayUseForFallback(material, "_MaskTex"), Is.EqualTo(!hidden));
        }

        private sealed class PackedMasks : MaterialOutputProcessor
        {
            internal int Failure;
            internal Texture2D Result;
            internal int Attempts;
            internal Texture2D[] Global;
            internal PackedMasks Other;
            internal Texture2D[] Subset;
            internal Texture2D[][] Pages;
            internal bool ExpectProtected;
            internal Func<MaterialTextureUse, int> Level;
            internal long[] Budgets;
            public override int TextureViewFallbackMip(MaterialTextureUse input) => Level?.Invoke(input) ?? 0;
            public override bool UsesTextureViews => Global != null;
            public override void PackTextures(AvatarMaterialAnalysis view, MaterialTexturePacking packing)
            {
                Budgets = Global.Select(packing.ReclaimableBytes).ToArray();
                if (ExpectProtected)
                {
                    Assert.That(packing.CanPack(Global[0]), Is.True);
                    Assert.That(packing.CanPack(Global[1]), Is.False);
                    Assert.That(packing.TryPack(Global, new Pair(Global, this)), Is.False);
                    return;
                }
                Assert.That(packing.TryPack(Global, new Pair(Global, this)), Is.True);
                Assert.That(packing.TryPack(Global, new Pair(Global, this)), Is.False);
                Other?.PackTextures(view, packing);
            }
            public override MaterialDrawEncoder GetDrawEncoder(AvatarMaterialAnalysis view, Renderer renderer) => new Encoder(this);

            private sealed class Encoder : MaterialDrawEncoder
            {
                private readonly PackedMasks owner;
                internal Encoder(PackedMasks owner) { this.owner = owner; }
                public override IReadOnlyList<MaterialSampleSubset> SelectSamplingSubsets(MaterialSampler input)
                {
                    if (input.Property != "_MaskTex" || owner.Pages == null) return base.SelectSamplingSubsets(input);
                    owner.Attempts++;
                    return owner.Pages.Select(p => new MaterialSampleSubset(p, new Pair(p, owner))).ToArray();
                }
                public override MaterialSampleSubset SelectSamplingSubset(MaterialSampler input)
                {
                    if (input.Property != "_MaskTex" || owner.Subset == null) return null;
                    owner.Attempts++;
                    return new MaterialSampleSubset(owner.Subset, new Pair(owner.Subset, owner));
                }
                public override bool CanEncode(Material material, string property) => false;
                public override MaterialDrawEncoding Prepare(MaterialDrawRequest request) => null;
                public override MaterialSampleEncoding SelectSampling(MaterialSampler input)
                {
                    if (input.Property != "_MaskTex" || input.Images.Count != 2) return null;
                    owner.Attempts++;
                    return new Pair(input.Images, owner);
                }
            }

            private sealed class Pair : MaterialSampleEncoding
            {
                private readonly IReadOnlyList<Texture2D> input;
                private readonly PackedMasks owner;
                internal Pair(IReadOnlyList<Texture2D> group, PackedMasks processor) { input = group; owner = processor; }
                public override Texture2D CreateImage()
                {
                    if (owner.Failure == 1) return null;
                    var a = input[0];
                    if (owner.Failure == 4)
                    {
                        var large = new Texture2D(a.width * 2, a.height, a.format, a.mipmapCount, true);
                        TexturePayload.CopySampling(a, large);
                        large.Apply(false, false);
                        Assert.That(TextureMipChain.EnableStreaming(large, a.streamingMipmapsPriority), Is.True);
                        return owner.Result = large;
                    }
                    var original = a.GetRawTextureData();
                    var other = input[1].GetRawTextureData();
                    for (int i = 0; i < original.Length; i += 4) original[i + 1] = other[i];
                    var result = new Texture2D(a.width, a.height, a.format, a.mipmapCount, true);
                    TexturePayload.CopySampling(a, result);
                    result.LoadRawTextureData(original);
                    result.Apply(false,false);
                    if (owner.Failure != 3)
                        Assert.That(TextureMipChain.EnableStreaming(result,a.streamingMipmapsPriority), Is.True);
                    return owner.Result = result;
                }

                public override string EmitMethods(MaterialSampleSymbols symbols)
                {
                    if (owner.Failure == 2) throw new InvalidOperationException("declined read");
                    string Body(string name, string args, string extra) =>
                        "float4 " + name + "(SamplerState s,float2 uv" + args + "){float4 v=" + symbols.Image + "." +
                        name + "(s,uv" + extra + ");return (" + symbols.ImageIndex + "==0u?v.r:v.g).xxxx;}\n";
                    return Body("Sample","","") + Body("SampleLevel",",float l",",l");
                }
            }
        }

        [TestCase(false, 0)]
        [TestCase(true, 0)]
        [TestCase(true, 2)]
        [TestCase(false, 4)]
        public void MaterialApiTestsIndependentFallbackRetainsNativeMipsAndDrawState(bool alias, int failure)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Different draws"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var shader = Fixture(Source.Replace("_MainTex", "_Mirror").Replace("_MaskTex", "_MainTex"));
            var mesh = TwoQuads();
            var left = Image(32, 23, mips: true);
            var right = Image(32, 161, mips: true);
            var originals = new[] { left, right, left };
            var renderers = new List<SkinnedMeshRenderer>();
            var materials = new List<Material>();
            for (int i = 0; i < originals.Length; i++)
            {
                var child = new GameObject("Part" + i);
                child.transform.SetParent(root.transform);
                var part = child.AddComponent<SkinnedMeshRenderer>();
                part.sharedMesh = mesh;
                var material = Own(new Material(shader));
                material.SetTexture("_MainTex", originals[i]);
                if (alias) material.SetTexture("_Mirror", originals[i]);
                material.SetTextureScale("_MainTex", new Vector2(2, -1));
                material.SetTextureOffset("_MainTex", new Vector2(.2f, i * .125f));
                material.renderQueue = 2001 + 500 * i;
                material.SetFloat("_S", i);
                part.sharedMaterial = material;
                materials.Add(material);
                renderers.Add(part);
            }
            var processor = new PackedMasks
            {
                Global = new[] { left, right },
                Level = reference => reference.Material == materials[2] ? 1 : 2,
                Failure = failure
            };
            var saved = new List<Object>();
            var log = new List<string>();
            var result = MaterialTexturePacking.Apply(processor, Observe(root), o => saved.Add(Own(o)), log);
            // The left image has two readers. Both must receive mip 1 and
            // the original smaller levels, with a single charge to the budget.
            Assert.That(processor.Budgets, Is.EqualTo(new long[] { 4096, 5120 }));
            Assert.That(result.Count, Is.EqualTo(failure == 0 ? 3 : 0), string.Join("\n", log));
            if (failure != 0)
            {
                Assert.That(saved, Is.Empty);
                Assert.That(renderers.Select(r => r.sharedMaterial), Is.EqualTo(materials));
                if (failure == 4) Assert.That(string.Join("\n", log), Does.Contain("would not save memory"));
                return;
            }

            Assert.That(saved.OfType<Texture2D>().Count(), Is.EqualTo(3));
            for (int i = 0; i < originals.Length; i++)
            {
                var part = renderers[i];
                var copy = part.sharedMaterial;
                var small = (Texture2D)copy.GetTexture("_MainTex");
                var level = i == 1 ? 2 : 1;
                Assert.That(part.sharedMesh, Is.SameAs(mesh));
                Assert.That(copy, Is.Not.SameAs(materials[i]));
                Assert.That(copy.renderQueue, Is.EqualTo(materials[i].renderQueue));
                Assert.That(copy.GetFloat("_S"), Is.EqualTo(i));
                Assert.That(materials[i].GetTexture("_MainTex"), Is.SameAs(originals[i]));
                Assert.That(copy.GetTextureScale("_MainTex"), Is.EqualTo(materials[i].GetTextureScale("_MainTex")));
                Assert.That(copy.GetTextureOffset("_MainTex"), Is.EqualTo(materials[i].GetTextureOffset("_MainTex")));
                Assert.That(copy.GetTexture("ALTO_Row__MainTex_Data"), Is.SameAs(processor.Result));
                Assert.That(small.streamingMipmaps, Is.True);
                Assert.That(TexturePayload.SameSampling(small, originals[i]), Is.True);
                if (alias) Assert.That(copy.GetTexture("_Mirror"), Is.SameAs(small));
                Assert.That(small.mipmapCount, Is.EqualTo(originals[i].mipmapCount - level));
                var src = TextureMipChain.Read(originals[i]);
                var dst = TextureMipChain.Read(small);
                for (int j = 0; j < dst.Levels; j++)
                    Assert.That(src.Level(j + level).SequenceEqual(dst.Level(j)), Is.True);
            }
            Assert.That(renderers[0].sharedMaterial.GetTexture("_MainTex"),
                Is.SameAs(renderers[2].sharedMaterial.GetTexture("_MainTex")));
        }

        [TestCase(0, false)]
        [TestCase(6, false)]
        [TestCase(-1, false)]
        [TestCase(1, true)]
        public void MaterialApiTestsIndependentFallbackVetoRetainsEveryReader(int level, bool integerLoad)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Retain"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var left = Image(32, 1, mips: true);
            var right = Image(32, 2, mips: true);
            var a = Own(new Material(Fixture()));
            a.SetTexture("_MaskTex", left);
            var code = Source.Replace("_MainTex", "_Mirror").Replace("_MaskTex", "_MainTex");
            if (integerLoad)
                code = code.Replace("Texture2D _MainTex;", "Texture2D _MainTex, _Mirror;")
                    .Replace("return _Power *", "return _Mirror.Load(int3(0,0,0)).r + _Power *");
            var b = Own(new Material(Fixture(code)));
            b.SetTexture("_MainTex", right);
            if (integerLoad) b.SetTexture("_Mirror", right);
            var r = root.AddComponent<SkinnedMeshRenderer>();
            r.sharedMesh = TwoQuads();
            r.sharedMaterials = new[] { a, b };
            var processor = new PackedMasks { Global = new[] { left,right }, Level = _ => level, ExpectProtected = true };
            var result = MaterialTexturePacking.Apply(processor, Observe(root), _ => Assert.Fail("Published an unsafe pack"), null);
            Assert.That(result.Count, Is.Zero);
            Assert.That(r.sharedMaterials, Is.EqualTo(new[] { a, b }));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MaterialApiTestsPackWholeAvatarOrRetainEverySharedReference(bool outside)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var left = Image(32, 36, mips: true);
            var right = Image(32, 72, mips: true);
            Assert.That(TextureMipChain.EnableStreaming(left, 1), Is.True);
            Assert.That(TextureMipChain.EnableStreaming(right, 1), Is.True);
            var a = Own(new Material(Fixture()));
            a.SetTexture("_MaskTex", left);
            var b = Own(new Material(Fixture(Source.Replace("_MaskTex", "_Other"))));
            b.SetTexture("_Other", right);
            var swap = Own(new Material(b));
            swap.renderQueue = 2453;
            SkinnedMeshRenderer Part(string name, Material material)
            {
                var go = new GameObject(name);
                go.transform.SetParent(root.transform, false);
                var renderer = go.AddComponent<SkinnedMeshRenderer>();
                renderer.sharedMesh = mesh;
                renderer.sharedMaterials = new[] { material,material };
                return renderer;
            }
            var first = Part("First",a);
            var second = Part("Second",b);
            var slot = EditorCurveBinding.PPtrCurve("First",typeof(SkinnedMeshRenderer),"m_Materials.Array.data[0]");
            var clip = Own(new AnimationClip());
            AnimationUtility.SetObjectReferenceCurve(clip,slot,new[] {
                new ObjectReferenceKeyframe { time = 0,value = a },new ObjectReferenceKeyframe { time = 1,value = swap } });
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Swap");
            var machine = Own(controller.layers[0].stateMachine);
            Own(machine.AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root,new Dictionary<object,VirtualAnimatorController> { [new object()] = copy },null,null);
            var inputs = new MaterialOutputInputs(root,snapshot,facts.Shaders,r => !outside || r != second,null,BuildTarget.StandaloneWindows64);
            var log = new List<string>();
            var processor = new PackedMasks { Global = new[] { left,right }, ExpectProtected = outside };
            var changes = MaterialTexturePacking.Apply(processor,inputs,o => Own(o),log);
            Assert.That(changes.Count, Is.EqualTo(outside ? 0 : 3), inputs.Issue + string.Join("\n",log));
            Assert.That((changes.Domains & AnalysisDomain.Animation) != 0, Is.EqualTo(!outside));
            var keys = copy.AllReachableNodes().OfType<VirtualClip>().Single().GetObjectCurve(slot);
            Assert.That(keys[0].value, Is.SameAs(first.sharedMaterial));
            Assert.That(AnimationUtility.GetObjectReferenceCurve(clip,slot)[1].value, Is.SameAs(swap));
            if (outside)
            {
                Assert.That(first.sharedMaterial, Is.SameAs(a));
                Assert.That(second.sharedMaterial, Is.SameAs(b));
                Assert.That(keys[1].value, Is.SameAs(swap));
            }
            else
            {
                Assert.That(first.sharedMaterial.GetTexture("ALTO_Row__MaskTex_Data"), Is.SameAs(processor.Result));
                Assert.That(second.sharedMaterial.GetTexture("ALTO_Row__Other_Data"), Is.SameAs(processor.Result));
                var changed = (Material)keys[1].value;
                Assert.That(changed.GetTexture("ALTO_Row__Other_Data"), Is.SameAs(processor.Result));
                Assert.That(changed.renderQueue, Is.EqualTo(2453));
            }
        }

        [TestCase(true, true, 2)]
        [TestCase(true, false, 1)]
        [TestCase(false, true, 1)]
        [TestCase(false, false, 0)]
        [TestCase(true, true, 2, true)]
        [TestCase(true, false, 1, true)]
        public void MaterialApiTestsShareOnlyIdenticalPhysicalTextureInputs(bool sameImage, bool sameDefault, int shared,
            bool nestedTransforms = false)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var shader = LinkedShader(
                nestedTransforms
                    ? "(READ_ST(_MaskTex, sampler_MaskTex, input.uv).r * 0.7 + READ_ST(_SecondTex, sampler_SecondTex, input.uv).r * 0.3)"
                    : "(SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r * 0.7 + SAMPLE(_SecondTex, sampler_SecondTex, input.uv).r * 0.3)",
                "Texture2D _SecondTex; SamplerState sampler_SecondTex;\n" + (nestedTransforms
                    ? "float4 _MaskTex_ST, _SecondTex_ST;\n" +
                      "#define EXPAND_ST(t,s,u) t.SampleLevel(s, u * t##_ST.xy + t##_ST.zw, 0)\n" +
                      "#define READ_ST(t,s,u) EXPAND_ST(t,s,u)\n" : ""),
                properties: "_SecondTex (\"Second\", 2D) = \"" + (sameDefault ? "white" : "black") + "\" {}");
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            var left = Image(16, 73);
            a.SetTexture("_MaskTex", left);
            b.SetTexture("_SecondTex", sameImage ? left : Image(32, 112));
            if (nestedTransforms)
                foreach (var material in new[] { a, b })
                {
                    material.SetTextureScale("_MaskTex", new Vector2(0.5f, 0.25f));
                    material.SetTextureOffset("_SecondTex", new Vector2(0.375f, 0.75f));
                }
            renderer.sharedMaterials = new[] { a, b };
            var expected = Pixels(mesh, false, a, b);
            var log = new List<string>();
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            var textures = renderer.sharedMaterial.GetTexturePropertyNames();
            Assert.That(textures.Count(n => n.StartsWith(MaterialRowBindings.Prefix + "SharedImage", StringComparison.Ordinal)),
                Is.EqualTo(shared));
            Assert.That(textures.Count(n => n.StartsWith(MaterialRowBindings.Prefix, StringComparison.Ordinal)), Is.EqualTo(4 - shared));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void MaterialApiTestsIndependentPacksCanShareAReaderEvenWhenOneDecoderFails(int invalid)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var shader = Fixture(Source.Replace("    _Power (", "    _LayerMask (\"Layer\",2D) = \"white\" {}\n    _Power (")
                .Replace("    Texture2D _MaskTex;", "    Texture2D _LayerMask;\n    SamplerState sampler_LayerMask;\n    Texture2D _MaskTex;")
                .Replace("return _Power *", "return (0.5 + 0.5*_LayerMask.Sample(sampler_LayerMask,input.uv).r)*_Power *"));
            var sources = new[] { Own(new Material(shader)), Own(new Material(shader)) };
            var a = new PackedMasks { Global = new[] { Image(32, 71, mips:true), Image(32, 49, mips:true) }, Failure = invalid == 1 ? 2 : 0 };
            var b = new PackedMasks { Global = new[] { Image(16, 33, mips:true), Image(16, 81, mips:true) }, Failure = invalid == 2 ? 2 : 0 };
            a.Other = b;
            for (int i = 0; i < 2; i++)
            {
                sources[i].SetTexture("_MaskTex", a.Global[i]);
                sources[i].SetTexture("_LayerMask", b.Global[i]);
            }
            renderer.sharedMaterials = sources;
            var expected = Pixels(mesh, false, sources);
            var saved = new List<Object>();
            var log = new List<string>();
            var result = MaterialTexturePacking.Apply(a, Observe(root), o => saved.Add(Own(o)), log);
            Assert.That(result.Count, Is.EqualTo(2), string.Join("\n", log));
            Assert.That(saved.OfType<Texture2D>().Count(), Is.EqualTo(invalid == 0 ? 2 : 1));
            for (int i = 0; i < 2; i++)
            {
                var changed = renderer.sharedMaterials[i];
                Assert.That(changed.GetTexture("_MaskTex"), Is.SameAs(invalid == 1 ? a.Global[i] : null));
                Assert.That(changed.GetTexture("_LayerMask"), Is.SameAs(invalid == 2 ? b.Global[i] : null));
                Assert.That(sources[i].GetTexture("_MaskTex"), Is.SameAs(a.Global[i]));
                Assert.That(sources[i].GetTexture("_LayerMask"), Is.SameAs(b.Global[i]));
            }
            CollectionAssert.AreEqual(expected, Pixels(mesh, false, renderer.sharedMaterials));
        }

        [TestCase(false,0)]
        [TestCase(true,0)]
        [TestCase(false,1)]
        [TestCase(true,2)]
        [TestCase(false,3)]
        public void MaterialApiTestsCanPackAcrossIncompatibleDraws(bool linked, int failure)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(linked ? LinkedShader("SAMPLE(_MaskTex,sampler_MaskTex,input.uv).r") : Fixture()));
            var b = Own(new Material(Fixture(Source.Replace("_MaskTex","_Gloss"))));
            var left = Image(32, 71, mips:true);
            var right = Image(32, 49, mips:true);
            Assert.That(TextureMipChain.EnableStreaming(left, 1), Is.True);
            Assert.That(TextureMipChain.EnableStreaming(right, 1), Is.True);
            a.SetTexture("_MaskTex",left);
            b.SetTexture("_Gloss",right);
            b.renderQueue = 2422;
            renderer.sharedMaterials = new[] { a,b };
            var expected = Pixels(mesh,false,a,b);
            var log = new List<string>();
            var processor = new PackedMasks { Global = new[] { left,right }, Failure = failure };
            var saved = new List<Object>();
            var changes = MaterialTexturePacking.Apply(processor, Observe(root),o => saved.Add(Own(o)),log);
            string reason = string.Join("\n",log);
            Assert.That(changes.Count,Is.EqualTo(failure == 0 ? 2 : 0),reason);
            Assert.That(saved.OfType<Texture2D>().Count(),Is.EqualTo(failure == 0 ? 1 : 0),reason);
            Assert.That(processor.Result != null,Is.EqualTo(failure == 0),reason);
            Assert.That(renderer.sharedMesh,Is.SameAs(mesh));
            var output = renderer.sharedMaterials;
            Assert.That(output.Length,Is.EqualTo(2));
            Assert.That(output[1].renderQueue,Is.EqualTo(2422));
            Assert.That(a.GetTexture("_MaskTex"),Is.SameAs(left));
            Assert.That(b.GetTexture("_Gloss"),Is.SameAs(right));
            if (failure == 0)
            {
                Assert.That(output[0].GetTexture("ALTO_Row__MaskTex_Data"),Is.SameAs(processor.Result));
                Assert.That(output[1].GetTexture("ALTO_Row__Gloss_Data"),Is.SameAs(processor.Result));
                Assert.That(output[0].GetTexture("_MaskTex"),Is.Null);
                Assert.That(output[1].GetTexture("_Gloss"),Is.Null);
            }
            else Assert.That(saved,Is.Empty);
            CollectionAssert.AreEqual(expected, Pixels(mesh, false, output),reason);
        }

        [TestCase(false,0)]
        [TestCase(true,0)]
        [TestCase(false,1)]
        [TestCase(true,2)]
        [TestCase(false,3)]
        public void MaterialApiTestsBindPackedMasksOrRetryIndependentImages(bool linked, int failure)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = linked ? LinkedShader("SAMPLE(_MaskTex,sampler_MaskTex,input.uv).r") : Fixture(Source);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            var left = Image(32, 98, mips:true);
            var right = Image(32, 45, mips:true);
            Assert.That(TextureMipChain.EnableStreaming(left, 1), Is.True);
            Assert.That(TextureMipChain.EnableStreaming(right, 1), Is.True);
            a.SetTexture("_MaskTex", left); b.SetTexture("_MaskTex", right);
            renderer.sharedMaterials = new[] { a,b };
            var expected = Pixels(mesh, false, a,b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var encoder = new PackedMasks {Failure = failure};
            var changes = MaterialDrawOptimization.Apply(Observe(root),MaterialMergeStrategy.MinimizeMaterialSlots,
                settings,null, o => Own(o),log,encoder);
            string reason = string.Join("\n",log);
            Assert.That(encoder.Attempts,Is.EqualTo(1),reason);
            Assert.That(changes.Count,Is.EqualTo(1),reason);
            Assert.That(encoder.Result != null,Is.EqualTo(failure == 0),reason);
            if (failure == 0)
            {
                Assert.That(encoder.Result.streamingMipmapsPriority,Is.EqualTo(1));
                Assert.That(renderer.sharedMaterial.GetTexture("_MaskTex"),Is.Null);
            }
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial),reason);
        }
        [TestCase(false, true, true, 0)]
        [TestCase(false, true, false, 0)]
        [TestCase(false, false, false, 0)]
        [TestCase(true, true, false, 0)]
        [TestCase(true, false, true, 0)]
        [TestCase(true, false, false, 0)]
        [TestCase(false, true, false, 1)]
        [TestCase(true, false, true, 2)]
        [TestCase(true, true, true, 3)]
        public void MaterialApiTestsMixNativeAndPackedReads(bool linked, bool useDefault, bool nativeFirst, int failure)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = linked ? LinkedShader("SAMPLE(_MaskTex,sampler_MaskTex,input.uv).r") : Fixture(Source);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var triangles = mesh.GetTriangles(0).Concat(mesh.GetTriangles(1)).ToArray();
            mesh.subMeshCount = 4;
            for (int i = 0; i < 4; i++) mesh.SetTriangles(triangles.Skip(3 * i).Take(3).ToArray(), i);
            var left = Image(32, 98, mips: true);
            var right = Image(32, 45, mips: true);
            Assert.That(TextureMipChain.EnableStreaming(left, 1), Is.True);
            Assert.That(TextureMipChain.EnableStreaming(right, 1), Is.True);
            var native = useDefault ? null : Image(16, 207);
            if (native)
            {
                native.wrapMode = TextureWrapMode.Clamp;
                native.filterMode = FilterMode.Point;
            }
            var images = nativeFirst ? new[] { native, left, right, left } : new[] { left, right, native, left };
            var materials = images.Select(image =>
            {
                var material = Own(new Material(shader));
                material.SetTexture("_MaskTex", image);
                return material;
            }).ToArray();
            renderer.sharedMaterials = materials;
            var expected = Pixels(mesh, false, materials);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            // Reverse the image order. The native row and the decoder use distinct, non-identity selectors.
            var encoder = new PackedMasks { Failure = failure, Subset = new[] { right, left } };
            var changes = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log, encoder);
            string reason = string.Join("\n", log);
            Assert.That(encoder.Attempts, Is.EqualTo(1), reason);
            Assert.That(changes.Count, Is.EqualTo(3), reason);
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1), reason);
            var result = renderer.sharedMaterial;
            var bound = result.GetTexturePropertyNames().Select(result.GetTexture).Where(image => image != null).ToArray();
            if (failure == 0)
            {
                Assert.That(encoder.Result != null && encoder.Result.streamingMipmaps, Is.True, reason);
                CollectionAssert.Contains(bound, encoder.Result);
                CollectionAssert.DoesNotContain(bound, left);
                CollectionAssert.DoesNotContain(bound, right);
            }
            else
            {
                Assert.That(encoder.Result == null, Is.True, reason);
                CollectionAssert.Contains(bound, left);
                CollectionAssert.Contains(bound, right);
            }
            if (native) CollectionAssert.Contains(bound, native);
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, result), reason);
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void MaterialApiTestsUseSeveralPagesPerPropertyOrRecoverWholeLayout(bool linked, bool overlap)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = linked ? LinkedShader("SAMPLE(_MaskTex,sampler_MaskTex,input.uv).r") : Fixture(Source);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var triangles = mesh.GetTriangles(0).Concat(mesh.GetTriangles(1)).ToArray();
            mesh.subMeshCount = 4;
            for (int i = 0; i < 4; i++) mesh.SetTriangles(triangles.Skip(3 * i).Take(3).ToArray(), i);
            var images = new[] { Image(32, 11, mips: true), Image(32, 63, mips: true), Image(32, 109, mips: true), Image(32, 228, mips: true) };
            foreach (var image in images) Assert.That(TextureMipChain.EnableStreaming(image,0), Is.True);
            var mats = images.Select(i => {
                var m = Own(new Material(shader)); m.SetTexture("_MaskTex", i); return m;
            }).ToArray();
            renderer.sharedMaterials = mats;
            var original = Pixels(mesh, false, mats);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var encoder = new PackedMasks { Pages = new[] {
                new[] { images[3], images[1] }, new[] { images[overlap ? 1 : 2], images[0] }
            } };
            var messages = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), messages, encoder);
            string reason = string.Join("\n", messages);
            Assert.That(changes.Count, Is.EqualTo(3), reason);
            var result = renderer.sharedMaterial;
            var bindings = result.GetTexturePropertyNames().Select(result.GetTexture).Where(t => t != null).ToList();
            Assert.That(encoder.Attempts, Is.EqualTo(1), reason);
            foreach (var image in images) Assert.That(bindings.Contains(image), Is.EqualTo(overlap), reason);
            if (!overlap) Assert.That(bindings.Count(t => t is Texture2D texture && texture.streamingMipmaps), Is.EqualTo(2), reason);
            CollectionAssert.AreEqual(original, Pixels(renderer.sharedMesh, false, result), reason);
        }

        [TestCase("white", true)]
        [TestCase("black", true)]
        [TestCase("gray", false)]
        [TestCase("bump", true)]
        [TestCase("bump", false)]
        [TestCase("red", false)]
        public void MaterialApiTestsPreserveImplicitDefaultsInBothRows(string kind, bool first)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var shader = LinkedShader("(0.125 + 0.75 * SAMPLE(_MaskTex, sampler_MaskTex, input.uv))", defaultTexture: kind);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            (first ? b : a).SetTexture("_MaskTex", Image(16,36));
            renderer.sharedMaterials = new[]{a,b};
            var expected = Pixels(mesh,false,a,b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root),MaterialMergeStrategy.MinimizeMaterialSlots,
                settings,null,o=>Own(o),log);
            Assert.That(changes.Count, Is.EqualTo(1),string.Join("\n",log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh,false,renderer.sharedMaterial));
        }
    }
}
