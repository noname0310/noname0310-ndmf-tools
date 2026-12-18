using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.Meshes;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        private void RequireD3D()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
        }

        [TestCase("alpha", "beta")]
        [TestCase("", "beta")]
        [TestCase("alpha", "")]
        public void MaterialTagPolicyOnlySkipsExactPrivateMetadata(string aValue, string bValue)
        {
            RequireD3D();
            var a = Own(new Material(Fixture(Source)));
            var b = Own(new Material(a));
            if (aValue.Length != 0) a.SetOverrideTag("_Note", aValue);
            if (bValue.Length != 0) b.SetOverrideTag("_Note", bValue);
            bool CanCombine(params string[] allowed)
            {
                var grant = new MeshPolicyGrant(MeshOptimizationPermissions.All, allowed);
                var plan = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(),
                    new VrcFallbackPropertyContract(), ignoredTags: grant.IgnoredTags);
                return plan.TryAppend(b, out _);
            }
            Assert.IsFalse(CanCombine());
            Assert.IsFalse(CanCombine("_note", "_No*", "_Note "));
            Assert.IsTrue(CanCombine("_Note"));
            Assert.AreEqual(aValue, a.GetTag("_Note", false, ""));
            Assert.AreEqual(bValue, b.GetTag("_Note", false, ""));
            b.SetFloat("_Power", .6f);
            Assert.IsTrue(CanCombine("_Note"));
            b.SetOverrideTag("_Other", "keep");
            Assert.IsFalse(CanCombine("_Note"));
            Assert.IsTrue(CanCombine("_Note", "_Other"));
            b.SetOverrideTag("RenderType", "Transparent");
            Assert.IsFalse(CanCombine("_Note", "_Other", "RenderType"));
        }

        private sealed class FallbackPolicy : MaterialDrawEncoder
        {
            public override bool AllowSecondaryFallbackChanges { get; }
            internal FallbackPolicy(bool allow) => AllowSecondaryFallbackChanges = allow;
            public override bool CanEncode(Material material, string property) => false;
            public override MaterialDrawEncoding Prepare(MaterialDrawRequest request) => null;
        }

        private sealed class UvRedirect : MaterialDrawEncoding
        {
            public override bool RemapPrimaryUv => true;
            public override Vector2 MapUv(int row, Vector2 original) => Vector2.one - original;
            public override void Apply(Material output, Action<UnityEngine.Object> save) { }
        }

        [TestCase(0, 1)]
        [TestCase(0, 7)]
        [TestCase(2, 7)]
        [TestCase(3, 7)]
        [TestCase(4, 7)]
        public void NativeRowBindingsPreserveSparseUvAliasesAndUntouchedSlots(int width, int read)
        {
            RequireD3D();
            var mesh = TwoQuads();
            var xyz = Enumerable.Repeat(new Vector4(.75f, .5f, .375f, .625f), mesh.vertexCount).ToArray();
            if (width == 2) mesh.SetUVs(3, xyz.Select(p => (Vector2)p).ToArray());
            if (width == 3) mesh.SetUVs(3, xyz.Select(p => (Vector3)p).ToArray());
            if (width == 4) mesh.SetUVs(3, xyz);
            var text = Source.Replace("float2 uv : TEXCOORD0;", "float4 probe : TEXCOORD0;")
                .Replace("position : POSITION; float4 probe : TEXCOORD0", "position : POSITION; float4 probe : TEXCOORD" + read)
                .Replace("o.uv = input.uv;", "o.probe = input.probe;")
                .Replace("_Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv).r", "input.probe");
            var probe = Own(new Material(Fixture(text)));
            var group = new MaterialRowMesh.Group
            {
                Stream = 5, Carrier = new MaterialRowShader.Carrier(5, true), Encoding = new UvRedirect()
            };
            group.Add(0, 1);
            var layout = new MaterialRowMesh(mesh, new[] { probe, probe }, new[] { group });
            var after = Own(layout.Build());
            Assert.AreNotEqual(mesh.uv[0], after.uv[0]);
            Assert.AreEqual(mesh.uv[4], after.uv[4]);
            Assert.IsTrue(after.HasVertexAttribute(VertexAttribute.TexCoord5));
            var expected = CapturePixels(mesh, false, false, probe, probe);
            Assert.IsTrue(expected.Any(b => b != 0));
            CollectionAssert.AreEqual(expected, CapturePixels(after, false, false, probe, probe));
        }

        [Test]
        public void NativeRowBindingsUseExactOwnersAndKeepThePhysicalLimit()
        {
            RequireD3D();
            const int count = 5;
            var names = Enumerable.Range(0, 26).Select(i => "_TestCol" + i).ToArray();
            var text = Source.Replace("_Power (", string.Concat(names.Select(n => "[HDR] " + n + " (\"Tint\", Color) = (1,1,1,1)\n")) + "_Power (")
                .Replace("float _Power;", string.Concat(names.Select(n => "float4 " + n + ";\n")) + "float _Power;")
                .Replace("return _Power", "return ((" + string.Join(" + ", names) + ") / 26) * _Power");
            var shader = Fixture(text);
            var mesh = Own(new Mesh());
            mesh.vertices = Enumerable.Range(0, count * 4).Select(k => new Vector3(
                2f * ((k / 4) + (k % 4 >= 2 ? 1 : 0)) / count - 1, (k % 4 == 1 || k % 4 == 2) ? 1 : -1, .5f)).ToArray();
            mesh.uv = new Vector2[mesh.vertexCount];
            mesh.subMeshCount = count;
            var source = new ShaderPropertyUsage();
            var materials = Enumerable.Range(0, count).Select(_ => Own(new Material(shader))).ToArray();
            var mask = Image(8, 25);
            var group = new MaterialRowMesh.Group();
            for (int i = 0; i < count; i++)
            {
                int k = i * 4;
                mesh.SetTriangles(new[] { k,k+1,k+2,k,k+2,k+3 }, i);
                materials[i].SetTexture("_MaskTex", mask);
                group.Add(i, i);
            }

            MaterialDrawContract Prepare(bool distinct)
            {
                var plan = new MaterialDrawContract(materials[0], source, new HashSet<string>(), new VrcFallbackPropertyContract());
                for (int i = 0; i < count; i++)
                {
                    for (int col = 0; col < names.Length; col++)
                    {
                        int j = distinct ? i : (i + col) % 3;
                        materials[i].SetColor(names[col], new Color(.1f * j, .02f * col, .25f, .8f));
                    }
                    Assert.That(plan.TryAppend(materials[i], out var issue), Is.True, issue);
                }
                return plan;
            }
            var all = Prepare(true);
            Assert.Throws<MaterialDrawLimitException>(() => new MaterialRowBindings(all, MaterialMergeStrategy.MinimizeMaterialSlots));
            var compact = Prepare(false);
            Assert.Throws<MaterialDrawLimitException>(() => new MaterialRowBindings(compact, MaterialMergeStrategy.PrioritizePerformance));
            using var rows = new MaterialRowBindings(compact, MaterialMergeStrategy.MinimizeMaterialSlots);
            Assert.That(rows.CompactUniforms, Is.True);
            Assert.That(rows.Properties.ToString(), Does.Not.Contain("_TestCol0_Color3"));
            var generated = MaterialRowShader.Generate(new MaterialProgramSource(shader), compact, rows, default);
            var combined = Own(UnityEngine.Object.Instantiate(materials[0]));
            combined.shader = Own(SharedShaderConstantSource.ImportRows(shader, generated, source, BuildTarget.StandaloneWindows64));
            rows.Bind(combined);
            var output = Own(new MaterialRowMesh(mesh, materials, new[] { group }).Build());
            CollectionAssert.AreEqual(Pixels(mesh, false, materials), Pixels(output, false, combined));
        }

        [Test]
        public void FallbackPolicyOnlyRelaxesSecondaryValues()
        {
            var shader = Fixture(Source.Replace("_Power", "_Glossiness")
                .Replace("_Face (", "_Cutoff (\"Alpha\", Float) = 0.5\n    _Face ("));
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            var writers = new HashSet<string>();
            var sources = new ShaderPropertyUsage();
            MaterialDrawContract Plan(bool allow = true) => new(a, sources, writers,
                new VrcFallbackPropertyContract(), new FallbackPolicy(allow));
            b.SetFloat("_Glossiness", .75f);
            Assert.IsFalse(Plan(false).TryAppend(b, out _));
            var relaxed = Plan();
            Assert.IsTrue(relaxed.TryAppend(b, out string issue), issue);
            Assert.AreEqual("_Glossiness", relaxed.Fields.Single().Name);
            Assert.IsEmpty(relaxed.Encoded);
            writers.Add("_Glossiness");
            Assert.IsFalse(Plan().TryAppend(b, out _));
            writers.Clear();
            void Block(Action<Material> edit)
            {
                var other = Own(new Material(b));
                edit(other);
                Assert.IsFalse(Plan().TryAppend(other, out _));
            }
            Block(m => m.SetTexture("_MainTex", Texture2D.blackTexture));
            Block(m => m.SetColor("_Color", Color.red));
            Block(m => m.SetFloat("_Cutoff", .15f));
            Block(m => m.SetFloat("_Write", 0));
            Block(m => m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FallbackPolicyKeepsFirstAnnotatedPropertiesAndStandardNames(bool standardFirst)
        {
            const string primary = "[MainTexture] _MainTex (\"Main\", 2D) = \"white\" {}\n" +
                                   "[MainColor] _Color (\"Fallback\", Color) = (1,1,1,1)\n";
            const string more = "[MainTexture] _OtherTex (\"Other\", 2D) = \"white\" {}\n" +
                                "[MainColor] _OtherColor (\"Other\", Color) = (1,1,1,1)\n";
            var shader = Fixture(Source.Replace("\r", "").Replace(
                "_MainTex (\"Main\", 2D) = \"white\" {}\n    _Color (\"Fallback\", Color) = (1,1,1,1)",
                standardFirst ? primary + more : more + primary));
            var a = Own(new Material(shader));
            a.SetColor("_Color", Color.red);
            a.SetColor("_OtherColor", Color.green);
            a.SetTexture("_MainTex", Texture2D.whiteTexture);
            a.SetTexture("_OtherTex", Texture2D.blackTexture);
            Assert.AreEqual(standardFirst ? Color.red : Color.green, a.color);
            Assert.AreEqual(standardFirst ? Texture2D.whiteTexture : Texture2D.blackTexture, a.mainTexture);
            foreach (string name in new[] { "_MainTex", "_Color", "_OtherTex", "_OtherColor" })
            {
                bool standard = name is "_Color" or "_MainTex";
                Assert.AreEqual(standard == standardFirst, VrcFallbackPropertyContract.PrimaryAttribute(shader, shader.FindPropertyIndex(name)), name);
                var b = Own(new Material(a));
                if (name.EndsWith("Tex", StringComparison.Ordinal)) b.SetTexture(name, Texture2D.grayTexture);
                else b.SetColor(name, Color.blue);
                var plan = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(),
                    new VrcFallbackPropertyContract(), new FallbackPolicy(true));
                Assert.AreEqual(!standard && standardFirst, plan.TryAppend(b, out string issue), name + ": " + issue);
            }
        }

        [Test]
        public void DisabledLightingPassRequiresAllRowsToAgree()
        {
            string text = Source.Replace("\r", "");
            int start = text.IndexOf(" Pass {", StringComparison.Ordinal);
            int end = text.IndexOf("\n}\nFallback", StringComparison.Ordinal);
            var extra = text.Substring(start, end - start).Replace("Name \"BASE\"",
                "Name \"OTHER\"\n    Tags { \"LightMode\"=\"Always\" }");
            var shader = Fixture(text.Insert(end, "\n" + extra));
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            var programs = new ShaderPropertyUsage().GetPrograms(shader);
            bool Passes() => MaterialDrawOptimization.IndependentPhases(programs, 2, rows: new[] { a, b });
            Assert.IsFalse(Passes());
            a.SetShaderPassEnabled("OTHER", false);
            b.SetShaderPassEnabled("OTHER", false);
            Assert.IsFalse(Passes(), "The pass name does not disable its LightMode.");
            a.SetShaderPassEnabled("Always", false);
            Assert.IsFalse(Passes());
            b.SetShaderPassEnabled("Always", false);
            Assert.IsTrue(Passes());
            Assert.IsFalse(MaterialDrawOptimization.IndependentPhases(programs, 2));
        }

        [Test]
        public void ImportedSourceChecksShaderLabStateAndProgramText()
        {
            RequireD3D();
            var shader = Fixture();
            var text = Source.Replace("Hidden/ALTO/DrawTest", shader.name);
            bool Matches(string candidate) => MaterialShaderSources.Verify(shader, candidate, "Assets/Import.test");
            Assert.IsTrue(Matches(text));
            Assert.IsFalse(Matches(text.Replace("Cull [_Face]", "Cull Off")));
            Assert.IsFalse(Matches(text.Replace("return _Power *", "return 0.75 * _Power *")));
            Assert.IsFalse(Matches(text.Replace("Name \"BASE\"", "Name \"OTHER\"")));
            Assert.IsFalse(Matches(text.Replace("_Power (\"Power\", Float) = 1", "_Power (\"Power\", Float) = 0")));
            Assert.IsFalse(Matches(text.Replace(shader.name, "Hidden/ALTO/Other")));
            Assert.IsTrue(shader != null);
        }

        [Test]
        public void FallbackPolicyKeepsUnrelatedSavedValuesAndWriters()
        {
            var shader = Fixture();
            var a = Own(new Material(shader));
            var sources = new ShaderPropertyUsage();
            var writers = new HashSet<string>();
            bool Accepts(string name, bool allow)
            {
                var b = Own(new Material(a));
                b.SetFloat("_Power", .7f);
                using var obj = new SerializedObject(b);
                var entries = obj.FindProperty("m_SavedProperties.m_Floats");
                int index = entries.arraySize++;
                var entry = entries.GetArrayElementAtIndex(index);
                entry.FindPropertyRelative("first").stringValue = name;
                entry.FindPropertyRelative("second").floatValue = .3f;
                obj.ApplyModifiedPropertiesWithoutUndo();
                var plan = new MaterialDrawContract(a, sources, writers,
                    new VrcFallbackPropertyContract(), new FallbackPolicy(allow));
                return plan.TryAppend(b, out _);
            }
            Assert.IsFalse(Accepts("_GlossMapScale", false));
            Assert.IsTrue(Accepts("_GlossMapScale", true));
            Assert.IsFalse(Accepts("_UnrelatedProperty", true));
            Assert.IsFalse(Accepts("_Cutoff", true));
            writers.Add("_GlossMapScale");
            Assert.IsFalse(Accepts("_GlossMapScale", true));
        }

        [Test]
        public void BlendingInAnOpaqueQueueRequiresSortingPermission()
        {
            RequireD3D();
            var shader = Fixture(Source);
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            var writers = new HashSet<string>();
            Assert.LessOrEqual(a.renderQueue, 2500);
            Assert.IsTrue(MaterialBlendState.ColorOverwrite(a, writers));
            writers.Add("_BlendTo");
            Assert.IsFalse(MaterialBlendState.ColorOverwrite(a, writers));
            writers.Clear();
            a.SetFloat("_BlendTo", (float)BlendMode.OneMinusSrcAlpha);
            b.SetFloat("_BlendTo", (float)BlendMode.OneMinusSrcAlpha);
            b.SetFloat("_Power", .75f);
            Assert.IsFalse(MaterialBlendState.ColorOverwrite(a, writers));
            var root = Own(new GameObject("Alpha ordering"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { a, b };
            int Apply(MeshOptimizationPermissions flags)
            {
                var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
                settings.RecordPermissions(renderer, flags);
                return MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                    settings, null, o => Own(o), new List<string>()).Count;
            }
            Assert.AreEqual(0, Apply(MeshOptimizationPermissions.MaterialSlotReordering));
            Assert.AreEqual(0, Apply(MeshOptimizationPermissions.TransparentSortingChanges));
            a.renderQueue = b.renderQueue = 3000;
            Assert.AreEqual(0, Apply(MeshOptimizationPermissions.BlendedMaterialOrderChanges));
            Assert.AreEqual(0, Apply(MeshOptimizationPermissions.TransparentSortingChanges));
            a.renderQueue = b.renderQueue = 2350;
            Assert.AreEqual(1, Apply(MeshOptimizationPermissions.BlendedMaterialOrderChanges));
        }

        [TestCase("Blend Off", true)]
        [TestCase("Blend One Zero, Zero One", false)]
        [TestCase("Blend One Zero, Zero One\n    ColorMask RGB", true)]
        [TestCase("Blend One Zero\n    BlendOp Min", false)]
        [TestCase("Blend 0 One Zero\n    Blend 1 SrcAlpha OneMinusSrcAlpha", false)]
        [TestCase("Blend DstColor Zero", false)]
        [TestCase("Blend One One\n    ColorMask 0", true)]
        public void BlendingChecksEnabledChannelsAndAdditionalTargets(string commands, bool expected)
        {
            var shader = Fixture(Source.Replace("Blend [_BlendFrom] [_BlendTo]", commands));
            var m = Own(new Material(shader));
            Assert.AreEqual(expected, MaterialBlendState.ColorOverwrite(m, new HashSet<string>()));
        }

        [Test]
        public void OnlyPlainDeclarationsCountAsUnreferencedAfterExpansion()
        {
            var inputs = new HashSet<string> { "_Map", "sampler_Map", "_Map_TexelSize" };
            string Check(string s) => MaterialRowShader.LinkedProof.FirstReference(s.Split(' '), inputs);
            const string decl = "Texture2D _Map ; SamplerState sampler_Map ; cbuffer A { float4 _Map_TexelSize ; }";
            Assert.IsNull(Check(decl));
            Assert.IsNull(Check("uniform sampler2D _Map ;"));
            foreach (var type in new[] { "TextureCube", "Texture3D", "Texture2DArray", "TextureCubeArray", "samplerCUBE", "sampler3D" })
            {
                Assert.IsNull(Check(type + " _Map ;"));
                Assert.AreEqual("_Map", Check(type + " _Map ; sample ( _Map ) ;"));
            }
            Assert.AreEqual("_Map", Check(decl + " return _Map . Load ( uv ) ;"));
            Assert.AreEqual("_Map", Check("Texture2D _Map [ 3 ] ;"));
            Assert.AreEqual("_Map", Check("return _Map ;"));
            Assert.AreEqual("_Map_TexelSize", Check(decl + " a = _Map_TexelSize ;"));
            Assert.AreEqual("sampler_Map", Check("t . Sample ( sampler_Map , uv ) ;"));
            Assert.AreEqual("_Map", Check("Texture2D _Map = other ;"));
        }

        [TestCase("2D")]
        [TestCase("Cube")]
        [TestCase("3D")]
        [TestCase("2DArray")]
        [TestCase("CubeArray")]
        public void MissingTextureIdRequiresAbsenceProofAndKeepsTheOriginal(string type)
        {
            var shader = Fixture(Source.Replace("_Power (", "_DisusedMap (\"Optional\", " + type + ") = \"\" {}\n    _Power ("));
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            Texture image = type switch
            {
                "Cube" => new Cubemap(1, TextureFormat.RGBA32, false),
                "3D" => new Texture3D(1, 1, 1, TextureFormat.RGBA32, false),
                "2DArray" => new Texture2DArray(1, 1, 1, TextureFormat.RGBA32, false),
                "CubeArray" => new CubemapArray(1, 1, TextureFormat.RGBA32, false),
                _ => new Texture2D(1, 1)
            };
            a.SetTexture("_DisusedMap", image);
            UnityEngine.Object.DestroyImmediate(image);
            b.SetFloat("_Power", .25f);
            int Id(string name)
            {
                using var obj = new SerializedObject(a);
                var entries = obj.FindProperty("m_SavedProperties.m_TexEnvs");
                for (int i = 0; i < entries.arraySize; ++i)
                {
                    var entry = entries.GetArrayElementAtIndex(i);
                    if (entry.FindPropertyRelative("first").stringValue == name)
                        return entry.FindPropertyRelative("second.m_Texture").objectReferenceInstanceIDValue;
                }
                throw new InvalidOperationException("Expected saved texture");
            }
            int before = Id("_DisusedMap");
            Assert.AreNotEqual(0, before);
            var writers = new HashSet<string>();
            var sources = new ShaderPropertyUsage();
            MaterialDrawContract Plan() => new(a, sources, writers, new VrcFallbackPropertyContract());
            var accepted = Plan();
            Assert.IsTrue(accepted.TryAppend(b, out string issue), issue);
            Assert.That(accepted.VerifyAbsent, Does.Contain("_DisusedMap"));
            Assert.That(accepted.VerifyAbsent, Does.Contain("sampler_DisusedMap"));
            Assert.That(accepted.NeedsLinkedProof, Is.True);
            if (type == "Cube")
            {
                var routed = accepted.WithIndependentReferences("_DisusedMap_HDR");
                Assert.NotNull(routed);
                Assert.True(routed.Fields.Single(f => f.Name == "_DisusedMap").Cube);
                Assert.That(routed.IndependentReferences, Does.Contain("_DisusedMap"));
                Assert.That(accepted.VerifyAbsent, Does.Contain("_DisusedMap_HDR"));
            }
            else if (type != "2D")
            {
                Assert.IsNull(accepted.WithIndependentReferences("_DisusedMap"));
                Assert.IsNull(accepted.WithIndependentReferences("_DisusedMap_HDR"));
                Assert.That(accepted.VerifyAbsent, Does.Contain("_DisusedMap_HDR"));
            }
            Assert.AreEqual(before, Id("_DisusedMap"));
            writers.Add("_DisusedMap_TexelSize");
            Assert.IsFalse(Plan().TryAppend(b, out _));
            writers.Clear();
            var main = new Texture2D(1, 1);
            a.SetTexture("_MainTex", main);
            UnityEngine.Object.DestroyImmediate(main);
            Assert.AreNotEqual(0, Id("_MainTex"));
            Assert.IsFalse(Plan().TryAppend(b, out _));
        }

        [TestCase(0, true)]
        [TestCase(1, true)]
        [TestCase(0, false)]
        [TestCase(1, false)]
        public void MissingTextureIdSurvivesAnActiveSampleOnItsOwnRow(int missing, bool persistent)
        {
            RequireD3D();
            var shader = LinkedShader("(.5 + .25 * SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r)");
            var root = Own(new GameObject("Unresolved mask"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var materials = new[] { Own(new Material(shader)), Own(new Material(shader)) };
            int reference;
            if (persistent)
            {
                string path = "Assets/ALTO-test-" + Guid.NewGuid().ToString("N") + ".mat";
                string guid = Guid.NewGuid().ToString("N");
                try
                {
                    string yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\n" +
                        "Material:\n  serializedVersion: 8\n  m_Name: MissingImage\n" +
                        "  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}\n" +
                        "  m_SavedProperties:\n    serializedVersion: 3\n    m_TexEnvs:\n" +
                        "    - _MaskTex:\n        m_Texture: {fileID: 2800000, guid: " + guid +
                        ", type: 3}\n        m_Scale: {x: 1, y: 1}\n        m_Offset: {x: 0, y: 0}\n";
                    System.IO.File.WriteAllText(path, yaml);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                    var original = AssetDatabase.LoadAssetAtPath<Material>(path);
                    reference = Saved(original, "_MaskTex");
                    Assert.AreNotEqual(0, reference);
                    materials[missing].SetTexture("_MaskTex", null);
                    SavedMaterialProperties.CopyEmptyTexture(original, "_MaskTex", materials[missing], "_MaskTex");
                    Assert.AreEqual(reference, Saved(original, "_MaskTex"));
                }
                finally { AssetDatabase.DeleteAsset(path); }
            }
            else
            {
                var image = new Texture2D(1, 1);
                reference = image.GetInstanceID();
                materials[missing].SetTexture("_MaskTex", image);
                UnityEngine.Object.DestroyImmediate(image);
            }
            materials[0].SetFloat("_Power", .25f);
            materials[1].SetFloat("_Power", .75f);
            renderer.sharedMaterials = materials;
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var pixels = Pixels(mesh, false, materials);
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            if (!persistent)
            {
                Assert.AreEqual(0, result.Count, string.Join("\n", log));
                CollectionAssert.AreEqual(materials, renderer.sharedMaterials);
                CollectionAssert.AreEqual(pixels, Pixels(renderer.sharedMesh, false, renderer.sharedMaterials));
                return;
            }
            Assert.AreEqual(1, result.Count, string.Join("\n", log));
            var merged = renderer.sharedMaterial;
            CollectionAssert.AreEqual(pixels, Pixels(renderer.sharedMesh, false, merged));
            int Saved(Material material, string name)
            {
                using var serialized = new SerializedObject(material);
                var entries = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var entry = entries.GetArrayElementAtIndex(i);
                    if (entry.FindPropertyRelative("first").stringValue == name)
                        return entry.FindPropertyRelative("second.m_Texture").objectReferenceInstanceIDValue;
                }
                Assert.Fail("Missing saved entry " + name);
                return 0;
            }
            for (int i = 0; i < materials.Length; i++)
            {
                int expected = i == missing ? reference : 0;
                Assert.AreEqual(expected, Saved(materials[i], "_MaskTex"));
                Assert.AreEqual(expected, Saved(merged, MaterialRowBindings.Prefix + "_MaskTex_" + i));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedSavedInputsDoNotNeedAbsenceProofForUnrelatedDifferences(bool sameIndex)
        {
            var shader = Fixture(Source.Replace("_Power (",
                "_Unused (\"Optional\", 2D) = \"white\" {}\n    _Power ("));
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            var shared = new Texture2D(1, 1);
            var broken = new Texture2D(1, 1);
            a.SetTexture("_MaskTex", shared);
            b.SetTexture("_MaskTex", shared);
            a.SetTexture("_Unused", broken);
            UnityEngine.Object.DestroyImmediate(shared);
            UnityEngine.Object.DestroyImmediate(broken);
            if (!sameIndex)
            {
                // A value outside the current Properties block can shift
                // indices of the remaining saved texture entries.
                using var serialized = new SerializedObject(b);
                var entries = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                entries.InsertArrayElementAtIndex(0);
                var inserted = entries.GetArrayElementAtIndex(0);
                inserted.FindPropertyRelative("first").stringValue = "_Archived";
                inserted.FindPropertyRelative("second.m_Texture").objectReferenceInstanceIDValue = 0;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            var requested = new HashSet<string>();
            Assert.IsTrue(SavedMaterialProperties.EquivalentExcept(a, b, (name, _) => name == "_Archived",
                name => requested.Add(name)));
            Assert.That(requested, Is.EquivalentTo(new[] { "_Unused" }));
        }

        [Test]
        public void CullOptInNeverUsesAFragmentKillToUndoEarlyDepthWrites()
        {
            RequireD3D();
            var shader = Fixture(Source.Replace("float4 frag(", "[earlydepthstencil] float4 frag("));
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            b.SetFloat("_Face", 2f);
            var root = Own(new GameObject("Early depth"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { a, b };
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.ShaderBasedCulling);
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), new List<string>());
            Assert.That(result.Count, Is.Zero);
            CollectionAssert.AreEqual(new[] {a,b}, renderer.sharedMaterials);
        }

        [TestCase(0, 2, "new")]
        [TestCase(1, 2, "existing")]
        [TestCase(2, 0, "macro")]
        [TestCase(1, 0, "inherited")]
        [TestCase(0, 2, "compact")]
        [TestCase(0, 1, "macro-disabled")]
        public void CullOptInMatchesBothWindings(int left, int right, string signature)
        {
            RequireD3D();
            var text = Source;
            if (signature == "existing")
                text = text.Replace("Varyings input)", "Varyings input, bool facing : SV_IsFrontFace)")
                    .Replace("return _Power *", "return (facing ? 0.875 : 1.0) * _Power *");
            else if (signature.StartsWith("macro", StringComparison.Ordinal))
                text = text.Replace("float4 frag(Varyings input)", @"
#ifdef PROBE_FEATURE
#define FACE_ARGUMENT(side) , bool side : SV_IsFrontFace
#else
#define FACE_ARGUMENT(side)
#endif
float4 frag(Varyings input FACE_ARGUMENT(front))");
            if (signature == "inherited")
                text = text.Replace("Cull [_Face] ", "").Replace("SubShader {", "SubShader {\n Cull [_Face]");
            if (signature == "compact") text = text.Replace("Cull [_Face]", "Cull[_Face]");
            var shader = Fixture(text);
            var a = Own(new Material(shader)); var b = Own(new Material(shader));
            if (signature == "macro") { a.EnableKeyword("PROBE_FEATURE"); b.EnableKeyword("PROBE_FEATURE"); }
            a.SetFloat("_Face", left); b.SetFloat("_Face", right);
            var root = Own(new GameObject("Culling"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            mesh.SetTriangles(new[] { 0, 1, 2, 0, 3, 2 }, 0);
            mesh.SetTriangles(new[] { 4, 5, 6, 4, 7, 6 }, 1);
            renderer.sharedMaterials = new[] { a, b };
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            var log = new List<string>();
            int Merge() => MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log).Count;
            Assert.That(Merge(), Is.Zero, "Cull must be opt-in");
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.ShaderBasedCulling);
            var expected = CapturePixels(mesh, false, false, a, b);
            Assert.IsTrue(expected.Any(v => v != 0));
            Assert.That(Merge(), Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1));
            var actual = CapturePixels(renderer.sharedMesh, false, false, renderer.sharedMaterial);
            Assert.IsTrue(actual.AsSpan().SequenceEqual(expected), "Coverage changed with the material index");
            Assert.That(a.GetFloat("_Face"), Is.EqualTo(left));
            Assert.That(b.GetFloat("_Face"), Is.EqualTo(right));
        }

        [TestCase("stencil")]
        [TestCase("stencil-writer")]
        [TestCase("writer")]
        [TestCase("fraction")]
        [TestCase("collision")]
        [TestCase("literal")]
        public void CullPlanRejectsUnprovenRenderStates(string reason)
        {
            var text = Source;
            if (reason == "collision") text = text.Replace("ZWrite [_Write]", "ZWrite [_Face]");
            if (reason == "literal") text = text.Replace("Pass [_Replace]", "Pass Replace");
            var shader = Fixture(text);
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            if (reason == "stencil") { a.SetFloat("_Replace", 2); b.SetFloat("_Replace", 2); }
            b.SetFloat("_Face", reason == "fraction" ? 1.25f : 2);
            var source = new MaterialProgramSource(shader, true);
            var writers = new HashSet<string>();
            if (reason == "writer") writers.Add("_Face");
            if (reason == "stencil-writer") writers.Add("_Replace");
            var contract = new MaterialDrawContract(a, new ShaderPropertyUsage(), writers,
                new VrcFallbackPropertyContract(), culling: () => source.Culling);
            Assert.IsFalse(contract.TryAppend(b, out _));
            Assert.IsEmpty(contract.CullFields);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void LinkedCubemapsKeepNativeFacesSamplersAndDecodeData(bool useDefault, bool helper)
        {
            RequireD3D();
            const string property = "_Environment (\"Environment\", Cube) = \"black\" {}";
            const string decl = "TextureCube _Environment; SamplerState sampler_Environment; float4 _Environment_HDR;";
            const string source = @"
                SamplerState custom_linear_clamp_sampler;
                float3 Shade(TextureCube image, float4 info, float3 dir)
                {
                    return image.SampleLevel(custom_linear_clamp_sampler, dir, 0).rgb * (0.5 + 0.25 * info.x);
                }
                #define PROBE(dir) Shade(_Environment, _Environment_HDR, dir)
                ";
            var shader = LinkedShader(helper ? "PROBE(float3(input.uv * 3 - 1.5, 1)).x" :
                "_Environment.SampleLevel(sampler_Environment, float3(input.uv * 3 - 1.5, 1), 0).r",
                decl + (helper ? source : ""), properties: property);
            Cubemap ImageCube(float start)
            {
                var cube = Own(new Cubemap(8, TextureFormat.RGBAHalf, true));
                for (int f = 0; f < 6; f++)
                    cube.SetPixels(Enumerable.Repeat(new Color(start + 0.02f * f, 0.25f, 0.5f), 64).ToArray(), (CubemapFace)f);
                cube.Apply();
                return cube;
            }
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            a.SetTexture("_Environment", ImageCube(0.22f));
            if (!useDefault) b.SetTexture("_Environment", ImageCube(0.72f));
            var root = Own(new GameObject("Cubemap rows"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { a, b };
            var expected = Pixels(mesh, false, a, b);
            CollectionAssert.AreNotEqual(expected, Pixels(mesh, false, b, a));
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.AreEqual(1, result.Count, string.Join("\n", log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [Test]
        public void LinkedCubemapsProtectExternalInputsAndOtherDimensions()
        {
            RequireD3D();
            var shader = LinkedShader("0.25", properties: "_Environment (\"Environment\", Cube) = \"black\" {}");
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            var writers = new HashSet<string>();
            MaterialDrawContract Group() => new(a, new ShaderPropertyUsage(), writers, new VrcFallbackPropertyContract());
            b.SetTexture("_Environment", Own(new Cubemap(4, TextureFormat.RGBA32, false)));
            foreach (string name in new[] { "_Environment", "_Environment_HDR", "_Environment_TexelSize", "sampler_Environment" })
            {
                writers.Add(name);
                Assert.False(Group().TryAppend(b, out _), name);
                writers.Clear();
            }
            var valid = Group();
            Assert.True(valid.TryAppend(b, out var issue), issue);
            Assert.True(valid.NeedsLinkedProof);
            b.SetTexture("_Environment", Own(new RenderTexture(4, 4, 0) { dimension = TextureDimension.Cube }));
            Assert.False(Group().TryAppend(b, out _));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void LinkedTexelSizeReadsFollowEachTextureAndItsDefault(bool useDefault, bool macro)
        {
            RequireD3D();
            const string declaration = "float4 _MaskTex_TexelSize;";
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r + _MaskTex_TexelSize.x",
                macro ? "#define INPUTS " + declaration + "\nINPUTS\n" : declaration);
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            a.SetTexture("_MaskTex", Image(16, 7));
            if (!useDefault) b.SetTexture("_MaskTex", Image(32, 33));
            var root = Own(new GameObject("Texture sizes"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { a, b };
            var expected = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.IsTrue(Pixels(renderer.sharedMesh, false, renderer.sharedMaterial).AsSpan().SequenceEqual(expected));
        }

        [TestCase(2, false)]
        [TestCase(3, false)]
        [TestCase(3, true)]
        [TestCase(4, false)]
        [TestCase(4, true)]
        public void LinkedHelperCanBorrowDistinctHardwareSamplers(int count, bool duplicate)
        {
            RequireD3D();
            var shader = LinkedShader("Borrow(input.uv) + SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r",
                @"Texture2D _MainTex;
                    float ReadSecond(float2 uv, SamplerState s) { return _MainTex.SampleLevel(s, uv, 0).g; }
                    float Borrow(float2 uv) { return ReadSecond(uv, sampler_MaskTex); }");
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            var image = Image(16, 7);
            a.SetTexture("_MainTex", image); b.SetTexture("_MainTex", image);
            a.SetTexture("_MaskTex", Image(16, 23));
            var points = Image(16, 51);
            points.filterMode = FilterMode.Point;
            points.wrapMode = TextureWrapMode.Clamp;
            b.SetTexture("_MaskTex", points);
            var root = Own(new GameObject("Samplers"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var materials = new List<Material> { a, b };
            for (int i = 2; i < count; ++i)
            {
                var c = Own(new Material(a));
                var view = Image(16, 11 + 3 * i);
                if (!duplicate || i != 2)
                {
                    view.filterMode = i == 2 ? FilterMode.Point : FilterMode.Bilinear;
                    view.wrapMode = i == 2 ? TextureWrapMode.Repeat : TextureWrapMode.Clamp;
                }
                c.SetTexture("_MaskTex", view);
                materials.Add(c);
                mesh.subMeshCount = i + 1;
                var indices = mesh.GetTriangles(i - 2);
                mesh.SetTriangles(indices.Take(3).ToArray(), i - 2);
                mesh.SetTriangles(indices.Skip(3).ToArray(), i);
            }
            if (duplicate) (materials[1], materials[2]) = (materials[2], materials[1]);
            if (duplicate && count == 4)
            {
                materials[3].SetTexture("_MaskTex", points);
                materials[3].SetFloat("_Power", .8f);
            }
            renderer.sharedMaterials = materials.ToArray();
            var expected = Pixels(mesh, false, materials.ToArray());
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(count - 1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials, Has.Length.EqualTo(1));
            Assert.IsTrue(Pixels(renderer.sharedMesh, false, renderer.sharedMaterial).AsSpan().SequenceEqual(expected));
        }

        [Test]
        public void BorrowedSamplersCanReturnToTheFirstImageIndependently()
        {
            RequireD3D();
            var shader = LinkedShader(
                "(Borrow(input.uv) + SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r + " +
                "SAMPLE(_DetailTex, sampler_DetailTex, input.uv).r) * 0.25",
                @"Texture2D _MainTex; Texture2D _DetailTex;
                  SamplerState sampler_DetailTex;
                  float Read(float2 uv, SamplerState s) { return _MainTex.SampleLevel(s, uv, 0).g; }
                  float Borrow(float2 uv) { return Read(uv, sampler_MaskTex) + Read(uv, sampler_DetailTex); }",
                properties: "_DetailTex (\"Detail\", 2D) = \"white\" {}");
            var root = Own(new GameObject("Independent samplers"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            mesh.subMeshCount = 4;
            for (int i = 0; i < 2; ++i)
            {
                var indices = mesh.GetTriangles(i);
                mesh.SetTriangles(indices.Take(3).ToArray(), i);
                mesh.SetTriangles(indices.Skip(3).ToArray(), i + 2);
            }
            var materials = new Material[4];
            var main = Image(16, 17);
            var images = new[] { Image(16, 13), Image(16, 19), Image(16, 23), Image(16, 29) };
            images[1].filterMode = images[3].filterMode = FilterMode.Point;
            for (int row = 0; row < materials.Length; ++row)
            {
                var material = materials[row] = Own(new Material(shader));
                material.SetTexture("_MainTex", main);
                material.SetTexture("_MaskTex", images[row & 1]);
                material.SetTexture("_DetailTex", images[2 + (row >> 1)]);
            }
            renderer.sharedMaterials = materials;
            var expected = Pixels(mesh, false, materials);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(3), string.Join("\n", log));
            StringAssert.Contains("[unroll(4)]", ShaderUtil.GetShaderData(renderer.sharedMaterial.shader)
                .GetSerializedSubshader(0).GetPass(0).SourceCode);
            Assert.IsTrue(Pixels(renderer.sharedMesh, false, renderer.sharedMaterial).AsSpan().SequenceEqual(expected));
        }

        [Test]
        public void IndependentSamplerRedirectOnlyReservesItsOwnBindings()
        {
            RequireD3D();
            var shader = LinkedShader(
                "ReadRedirect(input.uv) + SAMPLE(_DetailA, sampler_DetailA, input.uv).g + " +
                "SAMPLE(_DetailB, sampler_DetailB, input.uv).b",
                @"Texture2D _DetailA; SamplerState sampler_DetailA;
                  Texture2D _DetailB; SamplerState sampler_DetailB;
                  SamplerState ss_point_clamp_sampler;
                  #define sampler_MaskTex ss_point_clamp_sampler
                  float ReadRedirect(float2 uv) { return SAMPLE(_MaskTex, sampler_MaskTex, uv).r; }
                  #undef sampler_MaskTex",
                properties: "_DetailA (\"A\", 2D) = \"white\" {}\n _DetailB (\"B\", 2D) = \"white\" {}");
            var root = Own(new GameObject("Scoped sampler redirect"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var materials = new[] { Own(new Material(shader)), Own(new Material(shader)) };
            for (int i = 0; i < 2; ++i)
            {
                var image = Image(16, 17 + i);
                foreach (string name in new[] { "_MaskTex", "_DetailA", "_DetailB" })
                    materials[i].SetTexture(name, image);
            }
            renderer.sharedMaterials = materials;
            var expected = Pixels(mesh, false, materials);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterial.GetTexturePropertyNames()
                .Count(n => n.StartsWith(MaterialRowBindings.Prefix + "SharedImage", StringComparison.Ordinal)), Is.EqualTo(2));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [TestCase(8, true, 2)]
        [TestCase(16, false, 2)]
        public void IndependentSamplerLimitsSplitTheDrawInsteadOfLosingItsPrefix(int count, bool borrow, int expectedSlots)
        {
            RequireD3D();
            var shader = LinkedShader((borrow ? "Borrow(input.uv) + " : "") +
                "SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r",
                borrow ? @"Texture2D _MainTex;
                    float Fetch(float2 uv, SamplerState s) { return _MainTex.SampleLevel(s, uv, 0).g; }
                    float Borrow(float2 uv) { return Fetch(uv, sampler_MaskTex); }" : "");
            var root = Own(new GameObject("Split sampler layouts"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = Own(new Mesh());
            var materials = new Material[count];
            var main = Image(16, 12);
            var vertices = new List<Vector3>();
            var uv = new List<Vector2>();
            for (int i = 0; i < count; ++i)
            {
                float l = i * 2f / count - 1, r = (i + 1) * 2f / count - 1;
                vertices.AddRange(new[] { new Vector3(l,-1,.5f), new Vector3(l,1,.5f), new Vector3(r,1,.5f), new Vector3(r,-1,.5f) });
                uv.AddRange(new[] { new Vector2(-1,0), new Vector2(-1,1), new Vector2(2,1), new Vector2(2,0) });
                var m = materials[i] = Own(new Material(shader));
                var image = Image(16, 21 + i);
                if (borrow)
                {
                    image.filterMode = (i & 1) == 0 ? FilterMode.Point : FilterMode.Bilinear;
                    image.wrapModeU = (TextureWrapMode)(i >> 1);
                }
                m.SetTexture("_MainTex", main);
                m.SetTexture("_MaskTex", image);
            }
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.subMeshCount = count;
            for (int i = 0; i < count; ++i)
            {
                int p = i * 4;
                mesh.SetTriangles(new[] { p, p + 1, p + 2, p, p + 2, p + 3 }, i);
            }
            renderer.sharedMaterials = materials;
            var expected = Pixels(mesh, false, materials);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(expectedSlots), string.Join("\n", log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterials));
        }

        [TestCase("TEXCOORD", 7, false)]
        [TestCase("TEXCOORD", 7, true)]
        [TestCase("COLOR", 0, false)]
        [TestCase("COLOR", 0, true)]
        public void VertexStreamQuerySeparatesMeshInputsFromFragmentInterpolators(string name, int index, bool readMesh)
        {
            RequireD3D();
            string channel = "float4 testChannel : " + name + index + ";";
            string code = Source
                .Replace("struct Attributes {", "struct Attributes { " + (readMesh ? channel : ""))
                .Replace("struct Varyings {", "struct Varyings { " + channel)
                .Replace("o.uv = input.uv;", "o.uv = input.uv; o.testChannel = " +
                    (readMesh ? "input.testChannel;" : "input.position.yxwz;"))
                .Replace("return _Power *", "return input.testChannel + _Power *");
            var material = Own(new Material(Fixture(code)));
            var root = Own(new GameObject("Shader interfaces"));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterial = material;
            var inputs = Observe(root);
            var all = new ShaderInputQuery(new ShaderInputQuery.Semantic(name, (uint)index));
            var stream = ShaderInputQuery.VertexStream(name, (uint)index);
            string Issue(ShaderInputQuery query) =>
                inputs.Shaders.MeshInputs.Issue(material, renderer, inputs.Index, query, inputs.Target);
            Assert.AreNotEqual(all.Signature, stream.Signature);
            Assert.IsNotNull(Issue(all));
            if (readMesh) Assert.IsNotNull(Issue(stream));
            else Assert.IsNull(Issue(stream));
            Assert.IsNotNull(Issue(all));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void VertexStreamQuerySeparatesLightModeOverridesEvenWithTheSameShader(bool disableFirst)
        {
            RequireD3D();
            string text = Source.Replace("\r", "");
            int start = text.IndexOf(" Pass {", StringComparison.Ordinal);
            int end = text.IndexOf("\n}\nFallback", StringComparison.Ordinal);
            string optional = text.Substring(start, end - start)
                .Replace("Name \"BASE\"", "Name \"OPTIONAL\"\n    Tags { \"LightMode\"=\"Always\" }")
                .Replace("struct Attributes {", "struct Attributes { float2 testChannel : TEXCOORD7;")
                .Replace("o.uv = input.uv;", "o.uv = input.uv + input.testChannel;");
            var shader = Fixture(text.Replace("Name \"BASE\"", "Name \"BASE\"\n    Tags { \"LightMode\"=\"ForwardBase\" }")
                .Replace("\n}\nFallback", "\n" + optional + "\n}\nFallback"));
            var enabled = Own(new Material(shader));
            var disabled = Own(new Material(enabled));
            disabled.SetShaderPassEnabled("Always", false);
            enabled.SetShaderPassEnabled("OPTIONAL", false);
            var root = Own(new GameObject("Pass identities"));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { enabled, disabled };
            var inputs = Observe(root);
            var stream = ShaderInputQuery.VertexStream("TEXCOORD", 7);
            string Issue(Material material) => inputs.Shaders.MeshInputs.Issue(material, renderer, inputs.Index, stream, inputs.Target);
            if (!disableFirst) Assert.IsNotNull(Issue(enabled));
            Assert.IsNull(Issue(disabled));
            Assert.IsNotNull(Issue(enabled));
            Assert.IsNull(Issue(disabled));
            disabled.SetShaderPassEnabled("Always", true);
            Assert.IsNotNull(Issue(disabled));
            Assert.IsNotNull(inputs.Shaders.MeshInputs.Issue(shader, stream, inputs.Target));
        }

        [Test]
        public void LocalDrawInputsStillRequireACompilableDefaultImport()
        {
            RequireD3D();
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r");
            var a = Own(new Material(shader));
            a.EnableKeyword("PROBE_FEATURE");
            var b = Own(new Material(a));
            a.SetTexture("_MaskTex", Image(16, 3));
            b.SetTexture("_MaskTex", Image(32, 4));
            var sources = new ShaderPropertyUsage();
            var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out var issue), Is.True, issue);
            var program = new MaterialProgramSource(shader, true);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, linked: true);
            var carrier = new MaterialRowShader.Carrier(1);
            var text = MaterialRowShader.Generate(program, plan, rows, carrier);
            var proof = new MaterialRowShader.LinkedProof(plan, rows, program, carrier);
            Assert.That(proof.LocalInputs["PROBE_FEATURE"], Is.True);
            var control = Own(SharedShaderConstantSource.ImportRows(shader, text, sources,
                BuildTarget.StandaloneWindows64, new MaterialRowShader.LinkedProof(plan, rows, program, carrier)));
            Assert.That(control, Is.Not.Null);
            // The live keyword path is valid, but saving a fresh shader asset
            // can compile the keyword-free version before binding a material.
            const string invalid = "\n#ifndef PROBE_FEATURE\nfloat ForceFailure() { return UnknownOnImport; }\n#endif\n";
            var broken = text.Replace("#pragma target", invalid + "#pragma target");
            Assert.That(broken, Is.Not.EqualTo(text));
            var e = Assert.Throws<InvalidOperationException>(() =>
                Own(SharedShaderConstantSource.ImportRows(shader, broken, sources, BuildTarget.StandaloneWindows64, proof)));
            StringAssert.Contains("failed native compilation", e.Message);
        }

        [Test]
        public void LocalDrawInputsRequireAgreementAndCannotRestrictGlobalKeywords()
        {
            var shader = Fixture(Source.Replace("#pragma target", "#pragma multi_compile _ GLOBAL_DRAW_TEST\n    #pragma target"));
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            a.EnableKeyword("PROBE_FEATURE");
            var differing = SharedShaderConstantSource.FixedDrawInputs(new[] { a, b });
            Assert.IsFalse(differing?.ContainsKey("PROBE_FEATURE") == true);
            b.EnableKeyword("PROBE_FEATURE");
            var same = SharedShaderConstantSource.FixedDrawInputs(new[] { a, b });
            Assert.IsTrue(same["PROBE_FEATURE"]);
            Assert.IsFalse(same.ContainsKey("GLOBAL_DRAW_TEST"));
            a.DisableKeyword("PROBE_FEATURE"); b.DisableKeyword("PROBE_FEATURE");
            Assert.IsFalse(SharedShaderConstantSource.FixedDrawInputs(new[] { a, b })["PROBE_FEATURE"]);
        }
    }
}
