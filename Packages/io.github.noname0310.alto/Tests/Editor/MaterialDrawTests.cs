using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Build;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.Meshes;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        private readonly List<Object> assets = new();
        private T Own<T>(T item) where T : Object { assets.Add(item); return item; }
        [TearDown]
        public void Clear()
        {
            for (int i = assets.Count - 1; i >= 0; i--)
                if (assets[i] != null && !EditorUtility.IsPersistent(assets[i])) Object.DestroyImmediate(assets[i]);
            assets.Clear();
        }

        [Test]
        public void ScalarDeclarationIndexPreservesAliasesAndDefersConflictsToTheRequestedName()
        {
            const string code = @"
#define KIND uint
#define KIND uint
#define UNCERTAIN int
#define UNCERTAIN bool
#define FUNCTION(arg) int
#define VECTOR unsigned int
#define DISABLED uint
#undef DISABLED
int _One; bool _Two; KIND _Three; KIND _Three;
UNCERTAIN _Four; FUNCTION _Five; VECTOR _Six;
#if VARIANT
int _Conflict;
#else
uint _Conflict;
#endif
float _Other; int _Array[2]; float f(){ return _One; }";
            var program = new MaterialProgramSource.Program(code, 0, code.Length, "", "", true);
            Assert.AreEqual("int", program.ScalarType("_One"));
            Assert.AreEqual("bool", program.ScalarType("_Two"));
            Assert.AreEqual("uint", program.ScalarType("_Three"));
            foreach (string name in new[] { "_Four", "_Five", "_Six", "_Other", "_Array", "_Absent" })
                Assert.IsNull(program.ScalarType(name), name);
            Assert.Throws<InvalidOperationException>(() => program.ScalarType("_Conflict"));
            Assert.AreEqual("uint", program.ScalarType("_Three"));
        }

        private const string Source = @"Shader ""Hidden/ALTO/DrawTest"" {
Properties {
    _Face (""Face"", Float) = 0
    _Depth (""Depth"", Float) = 4
    _Write (""Write"", Float) = 1
    _Bits (""Bits"", Float) = 15
    _BlendFrom (""From"", Float) = 1
    _BlendTo (""To"", Float) = 0
    _S (""S"", Float) = 0
    _Read (""Read"", Float) = 255
    _Compare (""Compare"", Float) = 8
    _Replace (""Replace"", Float) = 0
    _TintVector (""Tint"", Vector) = (1,1,1,1)
    _Power (""Power"", Float) = 1
    _MaskTex (""Mask"", 2D) = ""white"" {}
    _MainTex (""Main"", 2D) = ""white"" {}
    _Color (""Fallback"", Color) = (1,1,1,1)
}
SubShader {
 Pass {
    Name ""BASE""
    Cull [_Face] ZTest [_Depth] ZWrite [_Write] ColorMask [_Bits]
    Blend [_BlendFrom] [_BlendTo]
    Stencil { Ref [_S] ReadMask [_Read] Comp [_Compare] Pass [_Replace] }
    HLSLPROGRAM
    #pragma target 4.5
    #pragma vertex vert
    #pragma fragment frag
    #pragma shader_feature_local _ PROBE_FEATURE
    struct Attributes { float4 position : POSITION; float2 uv : TEXCOORD0; };
    struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
    float4 _TintVector;
    float _Power;
    Texture2D _MaskTex;
    SamplerState sampler_MaskTex;
    Varyings vert(Attributes input)
    {
        Varyings o;
        o.position = input.position;
        o.uv = input.uv;
        return o;
    }
    float4 frag(Varyings input) : SV_Target
    {
        return _Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv).r;
    }
    ENDHLSL
 }
}
Fallback Off
}";

        private Shader Fixture(string text = Source)
        {
            text = text.Replace("Hidden/ALTO/DrawTest", "Hidden/ALTO/DrawTest/" + Guid.NewGuid().ToString("N"));
            var shader = Own(ShaderUtil.CreateShaderAsset(text, true));
            Assert.That(shader, Is.Not.Null);
            Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
            ShaderBuildSource.Register(shader, text, System.IO.Path.GetFullPath("Assets/Test.shader"));
            return shader;
        }

        [Test]
        public void DrawRequiresIdenticalPipelineAndPassState()
        {
            var first = Own(new Material(Fixture()));
            var sources = new ShaderPropertyUsage(); var fallback = new VrcFallbackPropertyContract();
            var writers = new HashSet<string>();
            MaterialDrawContract Plan() => new(first, sources, writers, fallback);
            var second = Own(new Material(first));
            second.SetFloat("_Power", 0.25f);
            second.SetVector("_TintVector", new Vector4(1, 0, 0, 0));
            var plan = Plan();
            Assert.That(plan.TryAppend(second, out string issue), Is.True, issue);
            Assert.That(plan.Fields.Count, Is.EqualTo(2));
            foreach (string state in new[] { "_Face", "_Depth", "_Write", "_Bits", "_BlendFrom", "_BlendTo",
                         "_S", "_Read", "_Compare", "_Replace" })
            {
                var third = Own(new Material(second));
                third.SetFloat(state, third.GetFloat(state) == 0 ? 1 : 0);
                Assert.That(plan.TryAppend(third, out issue), Is.False, state);
                StringAssert.Contains(state, issue);
                Assert.That(plan.Rows.Count, Is.EqualTo(2));
            }
            void Blocked(Action<Material> change)
            {
                var other = Own(new Material(second));
                change(other);
                Assert.That(Plan().TryAppend(other, out _), Is.False);
            }
            Blocked(m => m.SetShaderPassEnabled("BASE", false));
            Blocked(m => m.renderQueue = 2001);
            Blocked(m => m.SetOverrideTag("RenderType", "Transparent"));
            Blocked(m => m.EnableKeyword("PROBE_FEATURE"));
            Blocked(m => m.enableInstancing = true);
            Blocked(m => m.SetTextureOffset("_MaskTex", Vector2.one));
            Blocked(m => m.SetColor("_Color", Color.blue));
            Blocked(m => m.SetFloat("_Power", float.NaN));
            writers.Add("_Power");
            Assert.That(Plan().TryAppend(second, out _), Is.False);
        }

        [Test]
        public void CompactCopiesEveryMipAndChecksEveryUseOfTheMask()
        {
            var src = new MaterialProgramSource(Fixture());
            Assert.That(src.Reads("_MaskTex", out int width, out bool normalized), Is.True, src.Issue);
            Assert.That(width == 1 && normalized, Is.True);
            var other = new MaterialProgramSource(Fixture(Source.Replace(".r;", ".b;")));
            Assert.That(other.Reads("_MaskTex", out width, out _), Is.True);
            Assert.That(width, Is.EqualTo(4));
            var texture = Own(new Texture2D(8, 16, TextureFormat.RGBA32, true, true));
            texture.wrapModeU = TextureWrapMode.Repeat; texture.wrapModeV = TextureWrapMode.Mirror;
            texture.mipMapBias = -0.25f; texture.anisoLevel = 4; texture.filterMode = FilterMode.Trilinear;
            byte[] raw = new byte[TexturePayload.Bytes(texture)];
            new System.Random(334).NextBytes(raw);
            texture.LoadRawTextureData(raw); texture.Apply(false);
            var compact = Own(TexturePayload.Compact(texture, 1, false));
            Assert.That(compact, Is.Not.Null);
            Assert.That(compact.mipmapCount, Is.EqualTo(texture.mipmapCount));
            Assert.That(compact.format, Is.EqualTo(TextureFormat.R8));
            Assert.That(TexturePayload.SameSampling(texture, compact), Is.True);
            var bytes = TexturePayload.Read(compact);
            Assert.That(bytes.Length * 4, Is.EqualTo(raw.Length));
            for (int i = 0; i < bytes.Length; i++) Assert.That(bytes[i], Is.EqualTo(raw[i * 4]));
            var duplicate = Own(Object.Instantiate(texture));
            Assert.That(TexturePayload.Equal(texture, duplicate), Is.True);
            duplicate.wrapModeV = TextureWrapMode.Repeat;
            Assert.That(TexturePayload.Equal(texture, duplicate), Is.False);
            duplicate.wrapModeV = texture.wrapModeV;
            raw[raw.Length - 1] ^= 128; duplicate.LoadRawTextureData(raw); duplicate.Apply(false);
            Assert.That(TexturePayload.Equal(texture, duplicate), Is.False);
            Assert.That(TexturePayload.Compact(Own(new Texture2D(4, 4, TextureFormat.RGBA32, true, false)), 1, false), Is.Null);
        }

        [Test]
        public void TextureBlockCopyKeepsEachSmallMipAndPointConstantShrinksOnlyForNormalizedReads()
        {
            if (SystemInfo.SupportsTextureFormat(TextureFormat.BC5) && SystemInfo.SupportsTextureFormat(TextureFormat.BC4))
            {
                var src = Own(new Texture2D(16, 8, TextureFormat.BC5, true, true));
                var blocks = new byte[TexturePayload.Bytes(src)];
                new System.Random(839).NextBytes(blocks);
                src.LoadRawTextureData(blocks); src.Apply(false);
                var compact = Own(TexturePayload.Compact(src, 1, true));
                Assert.That(compact.format, Is.EqualTo(TextureFormat.BC4));
                var actual = TexturePayload.Read(compact);
                Assert.That(actual.Length * 2, Is.EqualTo(blocks.Length));
                for (int i = 0; i < actual.Length; i++) Assert.That(actual[i], Is.EqualTo(blocks[i / 8 * 16 + i % 8]));
            }
            var input = Own(new Texture2D(4, 8, TextureFormat.RGBA32, false, true));
            input.filterMode = FilterMode.Point;
            input.LoadRawTextureData(new byte[4 * 8 * 4]); input.Apply(false);
            Assert.That(TexturePayload.Compact(input, 4, false), Is.Null);
            var result = Own(TexturePayload.Compact(input, 4, true));
            Assert.That(result.width, Is.EqualTo(1)); Assert.That(result.height, Is.EqualTo(1));
        }

        private Texture2D Image(int size, int seed, bool readable = true, bool mips = false)
        {
            var result = Own(new Texture2D(size, size, TextureFormat.RGBA32, mips, true));
            byte[] values = new byte[TexturePayload.Bytes(result)];
            new System.Random(seed).NextBytes(values);
            result.LoadRawTextureData(values);
            result.wrapModeU = TextureWrapMode.Repeat; result.wrapModeV = TextureWrapMode.Mirror;
            result.filterMode = FilterMode.Bilinear;
            result.Apply(false, !readable);
            return result;
        }

        private Mesh TwoQuads()
        {
            var mesh = Own(new Mesh());
            mesh.vertices = new[] { new Vector3(-1,-1,0.5f), new Vector3(-1,1,0.5f), new Vector3(0,1,0.5f), new Vector3(0,-1,0.5f),
                                    new Vector3(0,-1,0.5f), new Vector3(0,1,0.5f), new Vector3(1,1,0.5f), new Vector3(1,-1,0.5f) };
            mesh.uv = new[] { new Vector2(-.25f,0), new Vector2(-.25f,1), new Vector2(2,1), new Vector2(2,0),
                            new Vector2(0,-.7f), new Vector2(0,1.8f), new Vector2(1,1.8f), new Vector2(1,-.7f) };
            mesh.subMeshCount = 2;
            mesh.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            mesh.SetTriangles(new[] { 4, 5, 6, 4, 6, 7 }, 1);
            return mesh;
        }

        private byte[] Draw(Mesh mesh, params Material[] materials) => Pixels(mesh, true, materials);

        private byte[] Pixels(Mesh mesh, bool checkChannels, params Material[] materials) =>
            CapturePixels(mesh, checkChannels, true, materials);

        private byte[] CapturePixels(Mesh mesh, bool checkChannels, bool bothDrawn, params Material[] materials)
        {
            var before = RenderTexture.active;
            var target = RenderTexture.GetTemporary(96, 96, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            try
            {
                RenderTexture.active = target; GL.Clear(true, true, Color.clear);
                for (int i = 0; i < materials.Length; i++)
                {
                    Assert.That(materials[i].SetPass(0), Is.True);
                    Graphics.DrawMeshNow(mesh, Matrix4x4.identity, i);
                }
                var result = Own(new Texture2D(96, 96, TextureFormat.RGBAFloat, false, true));
                result.ReadPixels(new Rect(0, 0, 96, 96), 0, 0);
                if (bothDrawn)
                {
                    Assert.That(result.GetPixel(20, 20).r, Is.GreaterThan(0f));
                    Assert.That(result.GetPixel(78, 20).g, Is.GreaterThan(0f));
                }
                if (checkChannels)
                {
                    Assert.That(result.GetPixel(20, 20).g, Is.Zero);
                    Assert.That(result.GetPixel(78, 20).r, Is.Zero);
                }
                return result.GetRawTextureData();
            }
            finally { RenderTexture.active = before; RenderTexture.ReleaseTemporary(target); }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void RoutedMaterialsDrawExactlyTheOriginalPixels(int kind)
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            string source = kind == 3 ? Source.Replace("_MaskTex.Sample(sampler_MaskTex, input.uv)",
                "_MaskTex.SampleLevel(sampler_MaskTex, input.uv, 0.0)") : Source;
            var shader = Fixture(source);
            var a = Own(new Material(shader)); var b = Own(new Material(shader));
            a.SetVector("_TintVector", new Vector4(.5f, 0, .3f, 1)); b.SetVector("_TintVector", new Vector4(0, 1, .15f, 1));
            b.SetFloat("_Power", .75f);
            a.SetTexture("_MaskTex", Image(16, 9));
            b.SetTexture("_MaskTex", kind == 0 ? a.GetTexture("_MaskTex") : Image(kind == 1 ? 16 : 32, 53));
            var sources = new ShaderPropertyUsage();
            var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out var issue), Is.True, issue);
            var mesh = TwoQuads();
            var expected = Draw(mesh, a, b);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots);
            var text = MaterialRowShader.Generate(new MaterialProgramSource(shader), plan, rows, default);
            var generated = Own(SharedShaderConstantSource.ImportRows(shader, text, sources, target));
            var combined = Own(Object.Instantiate(a)); combined.shader = generated; rows.Bind(combined);
            var colors = new Color32[8];
            for (int i = 0; i < 8; i++) colors[i] = new Color32(255, 255, 255, (byte)(i / 4));
            mesh.colors32 = colors;
            var indices = mesh.triangles;
            mesh.subMeshCount = 1; mesh.SetTriangles(indices, 0);
            Assert.That(Draw(mesh, combined).AsSpan().SequenceEqual(expected), Is.True);
        }

        [Test]
        public void MaterialRowValidationCachesOnlyTheIdenticalVerifiedProgram()
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) || !ContentFactCache.Enabled ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires the Windows shader validation backend and the analysis cache.");

            var shader = Fixture();
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            b.SetFloat("_Power", .25f);
            var contract = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(),
                new VrcFallbackPropertyContract());
            Assert.That(contract.TryAppend(b, out var reason), Is.True, reason);
            using var rows = new MaterialRowBindings(contract, MaterialMergeStrategy.MinimizeMaterialSlots);
            string source = MaterialRowShader.Generate(new MaterialProgramSource(shader), contract, rows, default);
            ContentFactCache.Statistics Stats() => ContentFactCache.Shared.Snapshot()
                .TryGetValue(AnalysisCacheContracts.MaterialRowValidation, out var stats) ? stats : new ContentFactCache.Statistics();

            var before = Stats();
            Own(SharedShaderConstantSource.ImportRows(shader, source, new ShaderPropertyUsage(), target));
            var first = Stats();
            Assert.That(first.Writes, Is.EqualTo(before.Writes + 1));
            Own(SharedShaderConstantSource.ImportRows(shader, source, new ShaderPropertyUsage(), target));
            Assert.That(Stats().Hits, Is.EqualTo(first.Hits + 1));
            Own(SharedShaderConstantSource.ImportRows(shader, source + "\n// changed program\n", new ShaderPropertyUsage(), target));
            Assert.That(Stats().Writes, Is.EqualTo(first.Writes + 1));
        }

        private MaterialOutputInputs Observe(GameObject root, Func<Material, bool> protectedUse = null)
        {
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController>(), null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, protectedUse, BuildTarget.StandaloneWindows64);
            Assert.That(inputs.Issue, Is.Null);
            return inputs;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EmptyRendererCannotParticipateInDrawPacking(bool skinned)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = skinned ? (Renderer)root.AddComponent<SkinnedMeshRenderer>() : root.AddComponent<MeshRenderer>();
            var shader = Fixture();
            var materials = new[] { Own(new Material(shader)), Own(new Material(shader)) };
            renderer.sharedMaterials = materials;
            Assert.That(root.GetComponent<MeshFilter>() == null, Is.True);
            var results = MaterialDrawOptimization.Apply(Observe(root),
                MaterialMergeStrategy.MinimizeMaterialSlots, null, null, obj => Own(obj), new List<string>());
            Assert.That(results.Count, Is.Zero);
            CollectionAssert.AreEqual(materials, renderer.sharedMaterials);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FinalStorageAndDrawPassesConvergeWithoutChangingSourceOrPixels(bool skinned)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var renderer = skinned ? (Renderer)root.AddComponent<SkinnedMeshRenderer>() : root.AddComponent<MeshRenderer>();
            if (skinned) ((SkinnedMeshRenderer)renderer).sharedMesh = mesh;
            else root.AddComponent<MeshFilter>().sharedMesh = mesh;
            var shader = Fixture();
            var a = Own(new Material(shader)); var b = Own(new Material(shader));
            a.SetVector("_TintVector", new Vector4(.5f, 0, .3f, 1)); b.SetVector("_TintVector", new Vector4(0, 1, .15f, 1));
            var tex = Image(16, 7); a.SetTexture("_MaskTex", tex); b.SetTexture("_MaskTex", Image(16, 19));
            renderer.sharedMaterials = new[] { a, b };
            var expected = Draw(mesh, a, b);
            var log = new List<string>();
            OptimizationChanges Store() => TextureStorageOptimization.Apply(Observe(root), true, obj => Own(obj), log);
            OptimizationChanges Merge() => MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, obj => Own(obj), log);
            Assert.That(Store().Count, Is.EqualTo(2), string.Join("\n", log));
            Assert.That(((Texture2D)renderer.sharedMaterial.GetTexture("_MaskTex")).format, Is.EqualTo(TextureFormat.R8));
            Assert.That(Store().Count, Is.Zero);
            Assert.That(MaterialDrawOptimization.Apply(Observe(root, m => m == renderer.sharedMaterial),
                MaterialMergeStrategy.MinimizeMaterialSlots, null, null, obj => Own(obj), log).Count, Is.Zero);
            Assert.That(Merge().Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1));
            var output = skinned ? ((SkinnedMeshRenderer)renderer).sharedMesh : root.GetComponent<MeshFilter>().sharedMesh;
            Assert.That(output.subMeshCount, Is.EqualTo(1));
            Assert.That(output.vertexCount, Is.EqualTo(mesh.vertexCount));
            Assert.That(Draw(output, renderer.sharedMaterial).AsSpan().SequenceEqual(expected), Is.True);
            Assert.That(Merge().Count, Is.Zero);
            Assert.That(Store().Count, Is.Zero);
            Assert.That(a.GetTexture("_MaskTex"), Is.SameAs(tex));
            Assert.That(mesh.subMeshCount, Is.EqualTo(2));
            Assert.That(mesh.colors.Length, Is.Zero);
        }

        [Test]
        public void SplitEdgesPreserveEveryFrameAndWeightAndUnrelatedSlots()
        {
            var source = TwoQuads(); source.subMeshCount = 3;
            source.SetTriangles(new[] { 3, 2, 6, 3, 6, 7 }, 1);
            source.SetTriangles(new[] { 3, 4, 5 }, 2);
            source.colors32 = Enumerable.Repeat(new Color32(51, 107, 95, 235), 8).ToArray();
            var normals = Enumerable.Range(0, 8).Select(i => Vector3.one * i).ToArray();
            source.bindposes = new[] { Matrix4x4.identity, Matrix4x4.Translate(Vector3.left) };
            source.boneWeights = Enumerable.Range(0, 8).Select(i => new BoneWeight { weight0 = 1, boneIndex0 = i % 2 }).ToArray();
            source.AddBlendShapeFrame("Both", 30, normals, normals, normals);
            source.AddBlendShapeFrame("Both", 90, normals, normals, normals);
            var group = new MaterialRowMesh.Group();
            group.Add(0, 0); group.Add(1, 1);
            var map = new MaterialRowMesh(source, new Material[3], new[] { group });
            var output = Own(map.Build());
            Assert.That(output.vertexCount, Is.EqualTo(11));
            Assert.That(output.GetIndices(1), Is.EqualTo(source.GetIndices(2)));
            Assert.That(output.GetBlendShapeFrameCount(0), Is.EqualTo(2));
            var values = new Vector3[output.vertexCount]; var n = new Vector3[output.vertexCount]; var tan = new Vector3[output.vertexCount];
            output.GetBlendShapeFrameVertices(0, 1, values, n, tan);
            for (int i = 0; i < 12; i++)
            {
                int index = output.GetIndices(0)[i], previous = source.GetIndices(i / 6)[i % 6];
                Assert.That(output.vertices[index], Is.EqualTo(source.vertices[previous]));
                Assert.That(output.uv[index], Is.EqualTo(source.uv[previous]));
                Assert.That(output.colors32[index], Is.EqualTo(new Color32(51, 107, 95, (byte)(i / 6))));
                Assert.That(output.boneWeights[index].boneIndex0, Is.EqualTo(previous % 2));
                Assert.That(values[index], Is.EqualTo(normals[previous]));
                Assert.That(n[index], Is.EqualTo(normals[previous]));
                Assert.That(tan[index], Is.EqualTo(normals[previous]));
            }
            Assert.That(output.colors32[3].a, Is.EqualTo(235));
        }

        [TestCase(2, 1, 5000, true, false)]
        [TestCase(3, 2, 5000, true, false)]
        [TestCase(8, 3, 5000, true, false)]
        [TestCase(9, 1, 5000, true, true)]
        [TestCase(3, 4, 12, true, false)]
        [TestCase(3, 4, 5000, false, true)]
        [TestCase(6, 5, 5000, false, true)]
        [TestCase(3, 5, 5000, false, true, true)]
        [TestCase(4, 5, 5000, false, true, true)]
        public void SelectionWidthAndPixelTableMatchAllSourceRows(int count, int width, int triangles, bool varying, bool lookup,
            bool inline = false)
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var names = Enumerable.Range(0, width).Select(i => "_Value" + i).ToArray();
            var source = Source.Replace("_Power (", string.Concat(names.Select(n => n + " (\"Value\", Float) = 1\n")) + "_Power (")
                .Replace("float _Power;", string.Concat(names.Select(n => "float " + n + ";\n")) + "float _Power;")
                .Replace("return _Power", "return (" + string.Join(" + ", names) + ")");
            var shader = Fixture(source);
            var mats = new Material[count];
            var positions = new Vector3[count * 4];
            var uv = new Vector2[positions.Length];
            var mesh = Own(new Mesh());
            var mask = Image(8, 25);
            for (int i = 0; i < count; i++)
            {
                var mat = mats[i] = Own(new Material(shader));
                mat.SetTexture("_MaskTex", mask);
                for (int c = 0; c < width; c++) mat.SetFloat(names[c], (1 + i + c * 3) * 0.125f);
                float left = 2f * i / count - 1, right = 2f * (i + 1) / count - 1;
                int k = 4 * i;
                positions[k] = new Vector3(left,-1,.5f); positions[k + 1] = new Vector3(left,1,.5f);
                positions[k + 2] = new Vector3(right,1,.5f); positions[k + 3] = new Vector3(right,-1,.5f);
                uv[k] = Vector2.zero; uv[k + 1] = Vector2.up; uv[k + 2] = Vector2.one; uv[k + 3] = Vector2.right;
            }
            mesh.vertices = positions; mesh.uv = uv; mesh.subMeshCount = count;
            var sources = new ShaderPropertyUsage();
            var plan = new MaterialDrawContract(mats[0], sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            var group = new MaterialRowMesh.Group();
            for (int i = 0; i < count; i++)
            {
                int k = i * 4;
                mesh.SetTriangles(new[] { k,k+1,k+2,k,k+2,k+3 }, i);
                Assert.That(plan.TryAppend(mats[i], out var issue), Is.True, issue);
                group.Add(i, i);
            }
            var expected = Pixels(mesh, false, mats);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, triangles);
            Assert.That(rows.PassValues, Is.EqualTo(varying));
            Assert.That(rows.Lookup, Is.EqualTo(lookup));
            if (inline)
            {
                string original = rows.Properties.ToString();
                Assert.That(rows.TryInlineTable(), Is.True);
                Assert.That(rows.Lookup, Is.False);
                rows.RestoreLookup();
                Assert.That(rows.Lookup, Is.True);
                Assert.That(rows.Properties.ToString(), Is.EqualTo(original));
                Assert.That(rows.TryInlineTable(), Is.True);
            }
            else if (count > 4 || !lookup) Assert.That(rows.TryInlineTable(), Is.False);
            if (varying) Assert.That(rows.VaryingWidth, Is.EqualTo(width));
            var text = MaterialRowShader.Generate(new MaterialProgramSource(shader), plan, rows, default);
            var combined = Own(Object.Instantiate(mats[0]));
            combined.shader = Own(SharedShaderConstantSource.ImportRows(shader, text, sources, target));
            rows.Bind(combined);
            var output = Own(new MaterialRowMesh(mesh, mats, new[] { group }).Build());
            Assert.That(Pixels(output, false, combined).AsSpan().SequenceEqual(expected), Is.True);
        }

        [Test]
        public void SurplusMaterialsKeepTheirOriginalGeometryAndOrder()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires desktop shaders.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads(); mesh.subMeshCount = 3;
            mesh.SetTriangles(new[] { 3, 4, 6 }, 2);
            mesh.colors32 = Enumerable.Repeat(new Color32(1, 2, 3, 77), mesh.vertexCount).ToArray();
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = mesh;
            var a = Own(new Material(Fixture())); var b = Own(new Material(a)); b.SetFloat("_Power", 0.25f);
            var overlay = Own(new Material(a));
            renderer.sharedMaterials = new[] { a, b, a, overlay };
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, obj => Own(obj), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials[1], Is.SameAs(a));
            Assert.That(renderer.sharedMaterials[2], Is.SameAs(overlay));
            Assert.That(renderer.sharedMesh.subMeshCount, Is.EqualTo(2));
            Assert.That(renderer.sharedMesh.GetIndices(1), Is.EqualTo(mesh.GetIndices(2)));
            foreach (int i in mesh.GetIndices(2))
                Assert.That(renderer.sharedMesh.colors32[i], Is.EqualTo(mesh.colors32[i]));
        }

        [Test]
        public void ComponentQueriesSeparateAllColorFromItsFourthLane()
        {
            var all = new ShaderInputQuery(new ShaderInputQuery.Semantic("color", 0));
            var alpha = new ShaderInputQuery(8, new ShaderInputQuery.Semantic("COLOR0"));
            Assert.That(all.Signature, Is.Not.EqualTo(alpha.Signature));
            var inputs = new[] { new D3DShaderInputs.Input("COLOR", 7), new D3DShaderInputs.Input("COLOR", 8, 1) };
            Assert.That(all.MayReadCompiled(inputs), Is.True);
            Assert.That(alpha.MayReadCompiled(inputs), Is.False);
            Assert.That(alpha.MayReadCompiled(new[] { new D3DShaderInputs.Input("COLOR", 8) }), Is.True);
            Assert.That(alpha.MayReadCompiled(null), Is.True);
        }

        [TestCase(2, true, true, true)]
        [TestCase(3, true, true, true)]
        [TestCase(0, true, true, false)]
        [TestCase(1, true, true, false)]
        [TestCase(2, false, true, false)]
        [TestCase(2, true, false, false)]
        public void AnimatedUniformUsesOnlyThePrimaryAndParticipatingSlots(int swappedSlot, bool allowInitialChange,
            bool coverDifference, bool merged)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires desktop shaders.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var child = new GameObject("Child"); child.transform.SetParent(root.transform);
            var renderer = child.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            int first = swappedSlot == 0 ? 1 : 0;
            int count = first + 3;
            mesh.subMeshCount = count;
            for (int i = 2; i < count; i++) mesh.SetTriangles(new[] { 0, 2, 3 }, i);
            var a = Own(new Material(Fixture()));
            var b = Own(new Material(a));
            b.SetFloat("_Power", .4f);
            b.SetVector("_TintVector", new Vector4(.25f, 1, 1, 1));
            var fixedSlot = Own(new Material(a));
            fixedSlot.SetFloat("_Face", 2);
            var alternative = Own(new Material(fixedSlot));
            alternative.SetFloat("_Power", .75f);
            var slots = Enumerable.Repeat(fixedSlot, Math.Max(count, swappedSlot + 1)).ToArray();
            slots[first] = a;
            slots[first + 1] = b;
            renderer.sharedMaterials = slots;
            var clip = Own(new AnimationClip());
            EditorCurveBinding Swap(int i) => EditorCurveBinding.PPtrCurve("Child", typeof(SkinnedMeshRenderer), $"m_Materials.Array.data[{i}]");
            var binding = EditorCurveBinding.FloatCurve("Child", typeof(SkinnedMeshRenderer),
                "material._TintVector." + (coverDifference ? "x" : "y"));
            AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Linear(0, .5f, 1, .7f));
            AnimationUtility.SetObjectReferenceCurve(clip, Swap(swappedSlot), new[] {
                new ObjectReferenceKeyframe { time = 0, value = alternative },
                new ObjectReferenceKeyframe { time = 1, value = fixedSlot } });
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Control");
            var machine = Own(controller.layers[0].stateMachine);
            Own(machine.AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, null, BuildTarget.StandaloneWindows64);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, allowInitialChange ? MeshOptimizationPermissions.AnimatedMaterialDefaultChanges : MeshOptimizationPermissions.None);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(inputs, MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, x => Own(x), log);
            Assert.That(result.Count, Is.EqualTo(merged ? 1 : 0), inputs.Issue + string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(slots.Length - (merged ? 1 : 0)));
            var rewritten = copy.AllReachableNodes().OfType<VirtualClip>().Single();
            Assert.That(rewritten.GetFloatCurve(binding).keys, Is.EqualTo(AnimationUtility.GetEditorCurve(clip, binding).keys));
            Assert.That(rewritten.GetObjectCurve(Swap(swappedSlot - (merged ? 1 : 0))).Select(k => k.value),
                Is.EqualTo(new[] { alternative, fixedSlot }));
            Assert.That(b.GetVector("_TintVector").x, Is.EqualTo(.25f));
        }

        [Test]
        public void BodyOnlyReadersAndAnimatedSlotsRelocateTogether()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires desktop shaders.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads(); mesh.subMeshCount = 4;
            mesh.SetTriangles(new[] { 0,1,2 }, 2); mesh.SetTriangles(new[] { 3,4,7 }, 3);
            var child = new GameObject("Child"); child.transform.SetParent(root.transform);
            var smr = child.AddComponent<SkinnedMeshRenderer>();
            var emitter = new GameObject("Emission"); emitter.transform.SetParent(root.transform);
            var system = emitter.AddComponent<ParticleSystem>();
            smr.sharedMesh = mesh;
            var a = Own(new Material(Fixture())); var b = Own(new Material(a)); b.SetFloat("_Power", 0.25f);
            var alt = Own(new Material(a)); alt.SetFloat("_Power", 0.75f);
            smr.sharedMaterials = new[] { a, b, a, b };
            var shape = system.shape; shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.enabled = true; shape.skinnedMeshRenderer = smr; shape.useMeshMaterialIndex = true;
            shape.meshMaterialIndex = 2; shape.meshShapeType = ParticleSystemMeshShapeType.Triangle;
            shape.useMeshColors = false;
            EditorCurveBinding Slot(int slot) => EditorCurveBinding.PPtrCurve("Child", typeof(SkinnedMeshRenderer), $"m_Materials.Array.data[{slot}]");
            var clip = Own(new AnimationClip());
            AnimationUtility.SetObjectReferenceCurve(clip, Slot(3), new[] {
                new ObjectReferenceKeyframe { time = 0, value = alt }, new ObjectReferenceKeyframe { time = 1, value = b } });
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Swap");
            var machine = Own(controller.layers[0].stateMachine);
            Own(machine.AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, null, BuildTarget.StandaloneWindows64);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(inputs, MaterialMergeStrategy.MinimizeMaterialSlots, null, null, x => Own(x), log);
            Assert.That(result.Count, Is.EqualTo(1), inputs.Issue + string.Join("\n", log));
            Assert.That((result.Domains & AnalysisDomain.Animation) != 0, Is.True);
            Assert.That(system.shape.meshMaterialIndex, Is.EqualTo(1));
            Assert.That(smr.sharedMesh.GetIndices(1), Is.EqualTo(mesh.GetIndices(2)));
            Assert.That(smr.sharedMaterials[2], Is.SameAs(b));
            var rewritten = copy.AllReachableNodes().OfType<VirtualClip>().Single();
            Assert.That(rewritten.GetObjectCurve(Slot(3)), Is.Null);
            Assert.That(rewritten.GetObjectCurve(Slot(2)).Select(k => k.value), Is.EqualTo(new[] { alt,b }));
            Assert.That(AnimationUtility.GetObjectReferenceCurve(clip, Slot(3)).Length, Is.EqualTo(2));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void ExistingVertexColorStaysObservableWhenAlphaCarriesTheRow(bool changesInsideGroup, bool distinctRows)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires desktop shaders.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var colors = Enumerable.Range(0, 8).Select(i => new Color(.5f, .25f, i / 16f,
                changesInsideGroup ? (i + 1) / 16f : distinctRows && i < 4 ? 0.125f : .75f)).ToArray();
            mesh.colors = colors;
            var shader = Fixture(Source.Replace("struct Attributes {", "struct Attributes { float4 tint : COLOR;")
                .Replace("o.uv = input.uv;", "o.uv = input.uv * input.tint.a + input.tint.gb;"));
            var first = Own(new Material(shader));
            first.SetTexture("_MaskTex", Image(8, 19));
            var second = Own(new Material(first));
            second.SetFloat("_Power", .75f);
            var renderer = root.AddComponent<MeshRenderer>();
            var filter = root.AddComponent<MeshFilter>(); filter.sharedMesh = mesh;
            renderer.sharedMaterials = new[] { first, second };
            var before = Pixels(mesh, false, first, second);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, x => Own(x), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            if (changesInsideGroup)
            {
                // A small palette and the material row fit in the same byte.
                Assert.That(filter.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord7), Is.False);
                var encoded = filter.sharedMesh.colors32;
                for (int i = 0; i < encoded.Length; i++)
                    Assert.That(encoded[i].a & 1, Is.EqualTo(i / 4));
            }
            Assert.That(Pixels(filter.sharedMesh, false, renderer.sharedMaterials).AsSpan().SequenceEqual(before), Is.True);
            Assert.That(mesh.colors, Is.EqualTo(colors));
        }

        [Test]
        public void ChannelPackingRetainsGreenInItsOriginalLane()
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.RG16)) Assert.Ignore("Needs RG16 support.");
            var program = new MaterialProgramSource(Fixture(Source.Replace(".r;", ".grrg;")));
            Assert.That(program.Reads("_MaskTex", out int width, out _), Is.True);
            Assert.That(width, Is.EqualTo(2));
            var original = Image(16, 179, true, true);
            var compact = Own(TexturePayload.Compact(original, width, false));
            Assert.That(compact.format, Is.EqualTo(TextureFormat.RG16));
            byte[] input = TexturePayload.Read(original), output = TexturePayload.Read(compact);
            Assert.That(output.Length * 2, Is.EqualTo(input.Length));
            for (int i = 0; i < output.Length; i++) Assert.That(output[i], Is.EqualTo(input[i / 2 * 4 + i % 2]));
            Assert.That(TexturePayload.Compact(compact, width, false), Is.Null);
        }

        [TestCase(false)] [TestCase(true)]
        public void OpaqueBlockStorageRequiresEquivalentAlphaAndPaletteInEveryMip(bool linear)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT5) || !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1))
                Assert.Ignore("Needs BC1 and BC3 support.");
            var opaque = Own(new Texture2D(16, 16, TextureFormat.DXT5, true, linear));
            var data = new byte[TexturePayload.Bytes(opaque)];
            new System.Random(193).NextBytes(data);
            for (int i = 0; i < data.Length; i += 16)
            {
                for (int k = i; k < i + 8; k++) data[k] = 255; // Alpha code 7 when endpoints are equal.
                data[i + 9] = 0xE1; data[i + 11] = 0x30;
            }
            void Set() { opaque.LoadRawTextureData(data); opaque.Apply(false); }
            Set();
            var packed = Own(TexturePayload.CompactOpaqueBlocks(opaque));
            Assert.That(packed, Is.Not.Null, $"{opaque.graphicsFormat} {opaque.isDataSRGB}");
            Assert.That(packed.format, Is.EqualTo(TextureFormat.DXT1));
            Assert.That(packed.isDataSRGB, Is.EqualTo(opaque.isDataSRGB));
            var bytes = TexturePayload.Read(packed);
            Assert.That(bytes.Length * 2, Is.EqualTo(data.Length));
            for (int i = 0; i < bytes.Length; i++) Assert.That(bytes[i], Is.EqualTo(data[i / 8 * 16 + 8 + i % 8]));
            int last = data.Length - 16;
            data[last + 2] = 254; // Alpha index 6 is zero.
            Set(); Assert.That(TexturePayload.CompactOpaqueBlocks(opaque), Is.Null);
            data[last + 2] = 255; data[last + 9] = 0; data[last + 12] = 2;
            Set();
            var swapped = TexturePayload.Read(Own(TexturePayload.CompactOpaqueBlocks(opaque)));
            Assert.That(swapped[last / 2], Is.EqualTo(data[last + 10]));
            Assert.That(swapped[last / 2 + 1], Is.EqualTo(data[last + 11]));
            Assert.That(swapped[last / 2 + 2], Is.EqualTo(data[last + 8]));
            for (int i = 0; i < 4; i++) Assert.That(swapped[last / 2 + 4 + i], Is.EqualTo(data[last + 12 + i] ^ 0x55));
            data[last + 10] = data[last + 8]; data[last + 11] = data[last + 9];
            Set();
            var equal = TexturePayload.Read(Own(TexturePayload.CompactOpaqueBlocks(opaque)));
            Assert.That(BitConverter.ToUInt32(equal, last / 2 + 4), Is.Zero);
            Array.Clear(data, last + 12, 4);
            Set(); Assert.That(Own(TexturePayload.CompactOpaqueBlocks(opaque)), Is.Not.Null);
        }

        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void OpaqueStreamedBlockCompactionSamplesMatchAtEveryMip(bool linear, bool keepReadable)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT5) || !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1) ||
                !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Uses native D3D11 BC decoding and float readback.");
            var image = Own(new Texture2D(128, 64, TextureFormat.DXT5, true, linear));
            var data = new byte[TexturePayload.Bytes(image)];
            new System.Random(811).NextBytes(data);
            for (int i = 0; i < data.Length; i += 16)
            {
                for (int k = i; k < i + 8; k++) data[k] = 255;
                if (i % 3 == 0) { data[i + 8] = data[i + 10]; data[i + 9] = data[i + 11]; }
            }
            image.LoadRawTextureData(data); image.Apply(false, !keepReadable);
            Assert.That(TextureMipChain.EnableStreaming(image, 6), Is.True);
            var chain = TextureMipChain.Read(image);
            Assert.That(chain, Is.Not.Null);
            CollectionAssert.AreEqual(data, chain.Data.ToArray());
            Assert.That(image.isReadable, Is.EqualTo(keepReadable));
            var compact = Own(TexturePayload.CompactOpaqueBlocks(image));
            Assert.That(compact, Is.Not.Null);
            Assert.That(compact.streamingMipmaps, Is.True);
            Assert.That(compact.streamingMipmapsPriority, Is.EqualTo(6));
            Assert.That(compact.isReadable, Is.EqualTo(keepReadable));
            var original = TextureMipChain.Read(compact);
            foreach (int first in new[] { 1, 3 })
            {
                var reduced = Own(chain.CopyRgb(first));
                Assert.That(reduced.format, Is.EqualTo(TextureFormat.DXT1));
                Assert.That(reduced.streamingMipmapsPriority, Is.EqualTo(6));
                Assert.That(reduced.isReadable, Is.EqualTo(keepReadable));
                Assert.That(reduced.width, Is.EqualTo(image.width >> first));
                Assert.That(reduced.height, Is.EqualTo(image.height >> first));
                var tail = TextureMipChain.Read(reduced);
                Assert.That(tail.Levels, Is.EqualTo(original.Levels - first));
                for (int i = 0; i < tail.Levels; i++)
                    CollectionAssert.AreEqual(original.Level(i + first).ToArray(), tail.Level(i).ToArray());
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => chain.CopyRgb(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => chain.CopyRgb(chain.Levels));
            var probe = Own(new Material(Fixture(@"Shader ""Hidden/ALTO/DrawTest"" {
Properties { _MainTex(""A"", 2D) = ""white"" {} _B(""B"", 2D) = ""white"" {} }
SubShader { Pass { Cull Off ZWrite Off ZTest Always
CGPROGRAM
#pragma target 4.5
#pragma vertex vert
#pragma fragment frag
float4 vert(float4 p:POSITION) : SV_POSITION { return mul(UNITY_MATRIX_MVP, p); }
Texture2D _MainTex, _B;
int _Level;
float4 frag(float4 p:SV_POSITION) : SV_Target {
    int3 c = int3(int2(p.xy),_Level);
    return abs(_MainTex.Load(c) - _B.Load(c));
}
ENDCG
} } }")));
            probe.SetTexture("_B", compact);
            var previous = RenderTexture.active;
            try
            {
                for (int level = 0; level < image.mipmapCount; level++)
                {
                    int w = Math.Max(1, image.width >> level), h = Math.Max(1, image.height >> level);
                    var target = Own(new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear));
                    probe.SetInt("_Level", level);
                    Graphics.Blit(image, target, probe, 0);
                    RenderTexture.active = target;
                    var result = Own(new Texture2D(w, h, TextureFormat.RGBAFloat, false, true));
                    result.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    Assert.That(result.GetRawTextureData<float>().ToArray().Max(), Is.Zero, $"mip {level}");
                }
            }
            finally { RenderTexture.active = previous; }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DroppingAnUnusedBlockAlphaPlaneRequiresEveryConsumer(bool alpha)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1)) Assert.Ignore("Needs desktop block support.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(Fixture()));
            var b = Own(new Material(Fixture(Source.Replace("input.uv).r", alpha ? "input.uv).a" : "input.uv).g"))));
            var mask = Own(new Texture2D(64, 32, TextureFormat.DXT5, true, false));
            var bytes = mask.GetRawTextureData();
            new System.Random(3071).NextBytes(bytes);
            mask.LoadRawTextureData(bytes);
            mask.Apply(false, true);
            Assert.That(TextureMipChain.EnableStreaming(mask, 5), Is.True);
            a.SetTexture("_MaskTex", mask); b.SetTexture("_MaskTex", mask);
            a.SetVector("_TintVector", new Vector4(1, 0, 0, 1));
            b.SetVector("_TintVector", new Vector4(0, 1, 0, 1));
            renderer.sharedMaterials = new[] { a, b };
            var expected = Draw(renderer.sharedMesh, a, b);
            var log = new List<string>();
            var count = TextureStorageOptimization.Apply(Observe(root), false, o => Own(o), log).Count;
            var output = (Texture2D)renderer.sharedMaterial.GetTexture("_MaskTex");
            Assert.That(count, Is.EqualTo(alpha ? 0 : 2), string.Join("\n",log));
            Assert.That(output.format, Is.EqualTo(alpha ? TextureFormat.DXT5 : TextureFormat.DXT1));
            Assert.That(output.streamingMipmaps && output.streamingMipmapsPriority == 5);
            Assert.That(renderer.sharedMaterials[1].GetTexture("_MaskTex"), Is.SameAs(output));
            Assert.That(mask.format, Is.EqualTo(TextureFormat.DXT5));
            Assert.That(mask.isReadable, Is.False);
            CollectionAssert.AreEqual(expected, Draw(renderer.sharedMesh, renderer.sharedMaterials));
        }

        [Test]
        public void StreamSharingRequiresEveryMipAndIdenticalStreamingAndSamplerState()
        {
            var a = Own(new Texture2D(32, 32, TextureFormat.RGBA32, true, true));
            var bytes = new byte[TexturePayload.Bytes(a)];
            new System.Random(474).NextBytes(bytes);
            a.LoadRawTextureData(bytes);
            a.Apply(false);
            var b = Own(Object.Instantiate(a));
            Assert.That(TextureMipChain.EnableStreaming(a, 1), Is.True);
            Assert.That(TexturePayload.Equal(a, b, true), Is.False);
            Assert.That(TextureMipChain.EnableStreaming(b, 2), Is.True);
            Assert.That(TexturePayload.Equal(a, b, true), Is.False);
            Assert.That(TextureMipChain.EnableStreaming(b, 1), Is.True);
            Assert.That(TexturePayload.Equal(a, b, false), Is.False);
            Assert.That(TexturePayload.Equal(a, b, true), Is.True);
            b.wrapModeU = TextureWrapMode.Mirror;
            Assert.That(TexturePayload.Equal(a, b, true), Is.False);
            b.wrapModeU = a.wrapModeU;
            bytes[bytes.Length - 1] ^= 1;
            b.LoadRawTextureData(bytes);
            b.Apply(false);
            b.imageContentsHash = a.imageContentsHash;
            Assert.That(TexturePayload.Equal(a, b, true), Is.False);
        }

        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void IdenticalParticleResourcesShareWithoutChangingRendererOverrides(bool shareStreaming, bool shareMaterials)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var shader = Fixture();
            var a = Own(new Texture2D(16, 16, TextureFormat.RGBA32, true, true));
            var bytes = new byte[TexturePayload.Bytes(a)];
            new System.Random(354).NextBytes(bytes);
            a.LoadRawTextureData(bytes);
            a.Apply(false);
            Assert.That(TextureMipChain.EnableStreaming(a, 2), Is.True);
            var b = Own(Object.Instantiate(a));
            ParticleSystemRenderer Add(Texture2D texture, float value)
            {
                var go = new GameObject("Emitter");
                go.transform.SetParent(root.transform);
                go.AddComponent<ParticleSystem>();
                var renderer = go.GetComponent<ParticleSystemRenderer>();
                var material = Own(new Material(shader));
                material.SetTexture("_MainTex", texture);
                renderer.sharedMaterial = material;
                var block = new MaterialPropertyBlock();
                block.SetFloat("_Face", value);
                renderer.SetPropertyBlock(block);
                return renderer;
            }
            var first = Add(a, 3);
            var second = Add(b, 5);
            var original = second.sharedMaterial;
            int Store(Func<Material, bool> protect = null)
            {
                var inputs = Observe(root, protect);
                var changes = TextureStorageOptimization.Apply(inputs, shareMaterials, item => Own(item),
                    new List<string>(), shareStreaming: shareStreaming);
                Assert.That(TextureStorageOptimization.OnlySharesStaticParticleMaterials(inputs, changes),
                    Is.EqualTo(changes.Count != 0 && shareMaterials));
                return changes.Count;
            }
            Assert.That(Store(m => m == original), Is.Zero);
            Assert.That(Store(), Is.EqualTo(shareStreaming ? 1 : 0));
            Assert.That(Store(), Is.Zero);
            Assert.That(first.sharedMaterial == second.sharedMaterial, Is.EqualTo(shareMaterials && shareStreaming));
            Assert.That(first.sharedMaterial.GetTexture("_MainTex") == second.sharedMaterial.GetTexture("_MainTex"),
                Is.EqualTo(shareStreaming));
            Assert.That(original.GetTexture("_MainTex"), Is.SameAs(b));
            var result = new MaterialPropertyBlock();
            first.GetPropertyBlock(result);
            Assert.That(result.GetFloat("_Face"), Is.EqualTo(3));
            second.GetPropertyBlock(result);
            Assert.That(result.GetFloat("_Face"), Is.EqualTo(5));
        }

        [Test]
        public void SharingAParticleMaterialWithAMeshStillRechecksOutputConsumers()
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var first = root.AddComponent<MeshRenderer>();
            var material = Own(new Material(Fixture()));
            first.sharedMaterial = material;
            for (int i = 0; i < 2; i++)
            {
                var child = new GameObject("Emitter" + i);
                child.transform.SetParent(root.transform);
                child.AddComponent<ParticleSystem>();
                child.GetComponent<ParticleSystemRenderer>().sharedMaterial = i == 0
                    ? material : Own(new Material(material.shader));
            }
            var inputs = Observe(root);
            var changes = TextureStorageOptimization.Apply(inputs, true, item => Own(item), new List<string>());
            Assert.That(changes.Count, Is.EqualTo(1));
            Assert.That(TextureStorageOptimization.OnlySharesStaticParticleMaterials(inputs, changes), Is.False);
        }

        [Test]
        public void CompactPreservesStreamPriorityWithoutSharingResidency()
        {
            var image = Own(new Texture2D(32, 32, TextureFormat.RGBA32, true, true));
            var bytes = new byte[TexturePayload.Bytes(image)];
            new System.Random(276).NextBytes(bytes);
            image.LoadRawTextureData(bytes); image.Apply(false);
            Assert.That(TextureMipChain.EnableStreaming(image, -3), Is.True);
            var copy = Own(Object.Instantiate(image));
            Assert.That(TexturePayload.Equal(image, copy), Is.False);
            var narrow = Own(TexturePayload.Compact(image, 1, false));
            Assert.That(narrow, Is.Not.Null);
            Assert.That(narrow.streamingMipmaps && narrow.streamingMipmapsPriority == -3);
            var red = TexturePayload.Read(narrow, readStreaming: true);
            for (int i = 0; i < red.Length; i++) Assert.That(red[i], Is.EqualTo(bytes[i * 4]));
        }

        [Test]
        public void ExtraLightPassRequiresReorderAndDuplicateColorPassesAlwaysStaySeparate()
        {
            string probe = Source.Replace("    float4 _TintVector;", "").Replace("    float _Power;", "")
                .Replace("SubShader {", @"SubShader {
 HLSLINCLUDE
 float4 _TintVector;
 float _Power;
 ENDHLSL");
            probe = probe.Replace("\r", "");
            int start = probe.IndexOf(" Pass {", StringComparison.Ordinal);
            int end = probe.IndexOf("\n}\nFallback", StringComparison.Ordinal);
            string color = probe.Substring(start, end - start);
            string other = color.Replace("Name \"BASE\"", "Name \"DEPTH\"\n    Tags { \"LightMode\"=\"ShadowCaster\" }")
                .Replace("return _Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv).r;", "return _TintVector * _Power;");
            var shader = Fixture(probe.Insert(end, "\n" + other));
            var source = new MaterialProgramSource(shader);
            Assert.That(source.Issue, Is.Null);
            Assert.That(source.Programs.Count, Is.EqualTo(2));
            var sources = new ShaderPropertyUsage();
            var programs = sources.GetPrograms(shader);
            Assert.That(MaterialDrawOptimization.IndependentPhases(programs, source.Programs.Count), Is.True,
                programs.Uncertain + " " + programs.Passes.Count + " " + string.Join(", ", programs.Passes.Select(p =>
                    p.Pass.Name + " " + p.Pass.FindTagValue(new UnityEngine.Rendering.ShaderTagId("LightMode")).name)));
            foreach (var mode in new[] { "ForwardAdd", "ForwardBase", "Always" })
            {
                var conflict = Fixture(probe.Insert(end, "\n" + other.Replace("ShadowCaster", mode)));
                Assert.That(MaterialDrawOptimization.IndependentPhases(sources.GetPrograms(conflict), 2), Is.False);
                Assert.That(MaterialDrawOptimization.IndependentPhases(sources.GetPrograms(conflict), 2, true), Is.EqualTo(mode == "ForwardAdd"));
                Assert.That(MaterialDrawOptimization.IndependentPhases(sources.GetPrograms(conflict), 2, false, true), Is.False);
                Assert.That(MaterialDrawOptimization.IndependentPhases(sources.GetPrograms(conflict), 2, true, true), Is.True);
            }
            foreach (var mode in new[] { "Deferred", "CustomPass" })
            {
                var unknown = Fixture(probe.Insert(end, "\n" + other.Replace("ShadowCaster", mode)));
                Assert.That(MaterialDrawOptimization.IndependentPhases(sources.GetPrograms(unknown), 2, true, true), Is.False);
            }
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) return;
            var a = Own(new Material(shader)); var b = Own(new Material(a)); b.SetFloat("_Power", .25f);
            var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out string issue), Is.True, issue);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.PrioritizePerformance);
            var text = MaterialRowShader.Generate(source, plan, rows, default);
            var applied = Own(SharedShaderConstantSource.ImportRows(shader, text, sources, BuildTarget.StandaloneWindows64));
            Assert.That(applied.passCount, Is.EqualTo(2));
        }

        private Shader AlbedoShader() => Fixture(Source.Replace("_MainTex (\"Main\", 2D) = \"white\" {}", "")
            .Replace("_MaskTex", "_MainTex").Replace("float4 _TintVector;", "float4 _TintVector;\n    float4 _Color;")
            .Replace("return _Power *", "return _Color * _Power *").Replace("#pragma target", "#pragma shader_feature_local ALTO_TEST\n    #pragma target"));

        [TestCase("", "texture")]
        [TestCase("Toon", "texture")]
        [TestCase("Toon", "color")]
        [TestCase("ToonCutout", "color")]
        [TestCase("toonstandard", "texture")]
        [TestCase("toonstandardoutline", "color")]
        [TestCase("Toon", "transform")]
        [TestCase("Toon", "tag")]
        public void SafetyDifferencesKeepBothOriginalSlots(string tag, string difference)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var part = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = part.sharedMesh = TwoQuads();
            var a = Own(new Material(AlbedoShader()));
            a.SetOverrideTag("VRCFallback", tag);
            a.SetTexture("_MainTex", Image(16, 7));
            var b = Own(new Material(a));
            b.SetFloat("_Power", .5f);
            switch (difference)
            {
                case "texture": b.SetTexture("_MainTex", Image(32, 194)); break;
                case "color": b.SetColor("_Color", Color.green); break;
                case "transform": b.SetTextureOffset("_MainTex", new Vector2(.25f, 0)); break;
                case "tag": b.SetOverrideTag("VRCFallback", "Hidden"); break;
                default: Assert.Fail(difference); break;
            }
            var plan = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(),
                new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out string reason), Is.False, difference);
            Assert.That(reason, Is.Not.Empty);
            Assert.That(plan.Fields, Is.Empty);
            part.sharedMaterials = new[] { a, b };
            var generated = new List<Object>();
            var change = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, m => generated.Add(Own(m)), new List<string>());
            Assert.That(change.Count, Is.Zero);
            Assert.That(part.sharedMesh, Is.SameAs(mesh));
            CollectionAssert.AreEqual(new[] { a, b }, part.sharedMaterials);
            Assert.That(generated, Is.Empty);
        }

        [TestCase("Toon")]
        [TestCase("ToonCutout")]
        [TestCase("")]
        [TestCase("Hidden")]
        public void IndexedDrawKeepsSafetySelectionOriginalImagesAndUvChannels(string tag)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var part = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = part.sharedMesh = TwoQuads();
            mesh.uv8 = mesh.uv.Reverse().ToArray();
            var a = Own(new Material(AlbedoShader()));
            a.SetOverrideTag("VRCFallback", tag);
            a.EnableKeyword("ALTO_TEST");
            a.SetTexture("_MainTex", Image(16, 7));
            a.SetColor("_Color", new Color(.8f, .25f, .6f, .75f));
            a.SetTextureOffset("_MainTex", new Vector2(.1f, -.1f));
            a.SetTextureScale("_MainTex", new Vector2(1.5f, 2));
            var b = Own(new Material(a));
            a.SetVector("_TintVector", new Vector4(1, 0, .25f, 1));
            b.SetVector("_TintVector", new Vector4(0, 1, .5f, 1));
            b.SetFloat("_Power", .5f);
            if (tag == "Hidden")
            {
                b.SetColor("_Color", Color.green);
                b.SetTexture("_MainTex", Image(32, 194));
            }
            part.sharedMaterials = new[] { a, b };
            var expected = Draw(mesh, a, b);
            var log = new List<string>();
            var generated = new List<Object>();
            var change = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, m => generated.Add(Own(m)), log);
            Assert.That(change.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(part.sharedMaterials.Length, Is.EqualTo(1));
            var material = part.sharedMaterial;
            Assert.That(VrcFallbackPropertyContract.SameSelection(a, material), Is.True);
            Assert.That(material.IsKeywordEnabled("ALTO_TEST"), Is.True);
            Assert.That(material.GetTexture("_MainTex"), Is.SameAs(a.GetTexture("_MainTex")));
            Assert.That(material.GetColor("_Color"), Is.EqualTo(a.GetColor("_Color")));
            Assert.That(material.GetTextureScale("_MainTex"), Is.EqualTo(a.GetTextureScale("_MainTex")));
            Assert.That(material.GetTextureOffset("_MainTex"), Is.EqualTo(a.GetTextureOffset("_MainTex")));
            Assert.That(generated.OfType<Texture2D>(), Is.Empty);
            Assert.That(part.sharedMesh.uv, Is.EqualTo(mesh.uv));
            Assert.That(part.sharedMesh.uv8, Is.EqualTo(mesh.uv8));
            CollectionAssert.AreEqual(expected, Draw(part.sharedMesh, material));
        }

        [Test]
        public void GammaRangeUsesUnityColorSpaceConversionPerRow()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = TwoQuads();
            var part = root.AddComponent<SkinnedMeshRenderer>();
            part.sharedMesh = mesh;
            var shader = Fixture(Source.Replace("_Power (\"Power\", Float)", "[Gamma] _Power (\"Power\", Range(0,1))"));
            var a = Own(new Material(shader)); var b = Own(new Material(shader));
            a.SetFloat("_Power", .375f);
            b.SetFloat("_Power", .83f);
            part.sharedMaterials = new[] { a, b };
            TestContext.WriteLine("Test working space " + QualitySettings.activeColorSpace);
            var expected = Pixels(mesh, false, a, b);
            var log = new List<string>();
            Assert.That(MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.PrioritizePerformance,
                null, null, m => Own(m), log).Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(Pixels(part.sharedMesh, false, part.sharedMaterials).AsSpan().SequenceEqual(expected), Is.True);
        }

        private Shader LinkedShader(string expression, string extra = "", bool albedo = false, string scalarType = null,
            string defaultTexture = null, string properties = "", bool readColorUv = false,
            bool readSparseUv = false)
        {
            string text = Source.Replace("\r", "")
                .Replace("    _Power (", "    " + properties + "\n    _Power (")
                .Replace("#pragma target", "#define SAMPLE(img, s, uv) img.SampleLevel(s, uv, 0)\n    #pragma target")
                .Replace("Name \"BASE\"", "Name \"BASE\"\n    Tags { \"LightMode\"=\"ForwardBase\" }")
                .Replace("struct Attributes {", @"struct Attributes {
        #ifdef PROBE_FEATURE
        float4 tint : COLOR;
        #endif
        ")
                .Replace("o.uv = input.uv;", "o.uv = input.uv;\n#ifdef PROBE_FEATURE\n o.uv += input.tint.aa;\n#endif\n")
                .Replace("float4 frag(Varyings input)", extra + "\n    float4 frag(Varyings input, bool front : SV_IsFrontFace)")
                .Replace("_MaskTex.Sample(sampler_MaskTex, input.uv).r", expression)
                .Replace("return _Power *", "return (front ? 1 : 0.875) * _Power *");
            if (readColorUv) text = text.Replace("o.uv += input.tint.aa;", "o.uv += input.tint.aa + input.tint.rg * 0.173 + input.tint.bb * 0.29;");
            if (readSparseUv)
                text = text.Replace("float4 tint : COLOR;", "float4 tint : CoLoR00; float2 sparse : TeXcOoRd07;")
                    .Replace("float2 uv : TEXCOORD0;", "float2 uv : TeXcOoRd00;")
                    .Replace("o.uv += input.tint.aa", "o.uv += input.sparse * 0.37 + input.tint.aa");
            if (defaultTexture != null)
                text = text.Replace("_MaskTex (\"Mask\", 2D) = \"white\"", "_MaskTex (\"Mask\", 2D) = \"" + defaultTexture + "\"");
            if (scalarType != null) text = text.Replace("float _Power;", "#define CONTROL_TYPE " + scalarType + "\n CONTROL_TYPE _Power;")
                .Replace("_Power * _TintVector", "(_Power ? 0.75 : 0.25) * _TintVector")
                .Replace("_Power (\"Power\", Float)", "_Power (\"Power\", Int)");
            if (albedo) text = text.Replace("_MainTex (\"Main\", 2D) = \"white\" {}", "").Replace("_MaskTex", "_MainTex");
            int start = text.IndexOf(" Pass {", StringComparison.Ordinal);
            int end = text.IndexOf("\n}\nFallback", StringComparison.Ordinal);
            var owner = Fixture(text.Insert(end, "\n" + text.Substring(start, end - start)
                .Replace("ForwardBase", "ForwardAdd").Replace("Name \"BASE\"", "Name \"ADD\"")));
            ShaderUtil.RegisterShader(owner);
            string wrapper = text.Remove(start, end - start).Insert(start,
                " UsePass \"" + owner.name + "/BASE\"\n UsePass \"" + owner.name + "/ADD\"")
                .Replace("Hidden/ALTO/DrawTest\"", "Hidden/ALTO/Wrapper/" + Guid.NewGuid().ToString("N") + "\"");
            var shader = Own(ShaderUtil.CreateShaderAsset(wrapper, true));
            Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
            ShaderBuildSource.Register(shader, wrapper, System.IO.Path.GetFullPath("Assets/Wrapper.shader"),
                dependencies: new[] { owner });
            return shader;
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false, "SAMPLE(_MaskTex, sampler_MaskTex, max(input.uv * _Power, _TintVector.xy)).r")]
        [TestCase(true, false, "SAMPLE_ST(_MaskTex, sampler_MaskTex, input.uv * _Power).r")]
        public void ImportedPassesRespectOrderAndRouteMacroSamplesBeforeFaceSemantic(bool feature, bool albedo, string expression = null)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64))
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var shader = LinkedShader(expression ?? "SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r",
                expression == null ? "" : "float4 _MaskTex_ST;\n#define SAMPLE_ST(a,s,b) a.Sample(s,b*a##_ST.xy+a##_ST.zw)\n", albedo);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            mesh.colors = Enumerable.Range(0, mesh.vertexCount).Select(index =>
                new Color(.1f, .25f, .04f, index < 4 ? .75f : .125f)).ToArray();
            var a = Own(new Material(shader));
            if (feature) a.EnableKeyword("PROBE_FEATURE");
            if (albedo) a.SetOverrideTag("VRCFallback", "Hidden");
            var b = Own(new Material(a));
            if (expression != null) b.SetFloat("_Power", .7f);
            if (expression?.Contains("SAMPLE_ST") == true)
            {
                a.SetTextureOffset("_MaskTex", new Vector2(.12f, .7f));
                b.SetTextureScale("_MaskTex", new Vector2(.2f, 3.1f));
                b.SetTextureOffset("_MaskTex", new Vector2(-.5f, .03f));
            }
            string map = albedo ? "_MainTex" : "_MaskTex";
            a.SetTexture(map, Image(16, 7)); b.SetTexture(map, Image(32, 22));
            a.SetVector("_TintVector", new Vector4(.5f, 0, .3f, 1)); b.SetVector("_TintVector", new Vector4(0, 1, .15f, 1));
            renderer.sharedMaterials = new[] { a, b };
            var expected = Draw(mesh, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            var log = new List<string>();
            int Merge() => MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log).Count;
            Assert.That(Merge(), Is.Zero, string.Join("\n", log));
            Assert.That(log.Any(m => m.Contains("pass ordering")), Is.True, string.Join("\n", log));
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            Assert.That(Merge(), Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(1));
            Assert.That(renderer.sharedMaterial.passCount, Is.EqualTo(2));
            Assert.That(renderer.sharedMesh.uv, Is.EqualTo(mesh.uv));
            if (albedo) Assert.That(VrcFallbackPropertyContract.Tag(renderer.sharedMaterial), Is.EqualTo("Hidden"));
            CollectionAssert.AreEqual(expected, Draw(renderer.sharedMesh, renderer.sharedMaterial));
            CollectionAssert.AreEqual(expected, Draw(mesh, a, b));
        }

        [Test]
        public void LinkedTextureHelperRestoresPastedMaterialPropertiesAndUsesTheCorrectRow()
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var shader = LinkedShader("LOOKUP(_MaskTex, input.uv)", @"
                float _MaskTexAmount;
                float4 _MaskTex_Offset;
                float4 ReadLayer(Texture2D image, SamplerState samp, float2 uv, float4 offset, float scale)
                {
                    return image.Sample(samp, uv + offset.xy) * scale;
                }
                #define LOOKUP(t,u) ReadLayer(t,sampler##t,u,t##_Offset,t##Amount)
                #if defined(NOT_SELECTED)
                    void Unused() { bool _MaskTexAmount = false; }
                #endif
                ", properties:"_MaskTexAmount (\"Strength\", Float) = 1\n_MaskTex_Offset (\"Offset\", Vector) = (0.17,0.28,0,0)");
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(16, 71));
            b.SetTexture("_MaskTex", Image(32, 29));
            a.SetVector("_TintVector", new Vector4(.5f,0,.25f,1));
            b.SetVector("_TintVector", new Vector4(0,1,.4f,1));
            b.SetFloat("_MaskTexAmount", .35f);
            renderer.sharedMaterials = new[] { a,b };
            var expected = Draw(mesh, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(changes.Count, Is.EqualTo(1), string.Join("\n", log));
            CollectionAssert.AreEqual(expected, Draw(renderer.sharedMesh, renderer.sharedMaterial));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void LinkedReadsRespectNonLeadingTexturesAndConditionalSamplerRedirects(bool redirect, bool independent)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            string helper = @"
                SamplerState ss_point_clamp_sampler;
                void Shift(float2 uv, out float2 value) { value = uv + float2(.156, .366); }
                float2 ScaleUv(float2 uv, float2 scale) { return uv * scale; }
                float2 ScaleUv(float2 uv, float scale) { return ScaleUv(uv,float2(scale,scale)); }
                float3 Fetch(float2 uv, SamplerState samp, Texture2D image)
                {
                    float2 p;
                    Shift(uv,p);
                    return image.Sample(samp,p).rgb;
                }
                #if REDIRECT
                    #define sampler_MaskTex ss_point_clamp_sampler
                #endif
                float3 First(float2 uv) { return Fetch(float2(uv.x,uv.y), sampler_MaskTex, _MaskTex); }
                #if defined(sampler_MaskTex)
                    #undef sampler_MaskTex
                #endif
                ";
            var shader = LinkedShader("float4(First(input.uv),_MaskTex.Sample(sampler_MaskTex,frac(ScaleUv(input.uv,float2(.8,.9)))).r)",
                "#define REDIRECT " + (redirect ? "1" : "0") + "\n" + helper);
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(16, 19));
            var other = Image(32, 35);
            if (independent)
            {
                other.filterMode = FilterMode.Point;
                other.wrapModeU = TextureWrapMode.Clamp;
            }
            b.SetTexture("_MaskTex", other);
            renderer.sharedMaterials = new[] { a,b };
            var expected = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(changes.Count, Is.EqualTo(1), string.Join("\n", log));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [Test]
        public void RowSamplersShareOnlyEquivalentExplicitStatesWithinTheSameProperty()
        {
            var tex = Enumerable.Range(0, 10).Select(i => Image(i == 1 ? 32 : 16, i + 27, mips: i == 7)).ToArray();
            tex[2].wrapModeV = TextureWrapMode.Clamp;
            tex[3].filterMode = FilterMode.Point;
            tex[4].mipMapBias = -.25f;
            tex[5].anisoLevel = tex[0].anisoLevel == 1 ? 2 : 1;
            tex[6] = null;
            tex[8].filterMode = FilterMode.Point;
            tex[9].wrapModeU = TextureWrapMode.Mirror;
            var resource = new MaterialRowBindings.Resource
            {
                Name = "_Sample", Images = tex, HasDefault = true, SeparateFirst = true
            };
            resource.CaptureSamplers();
            Assert.That(resource.SameSampler, Is.False);
            Assert.That(resource.OwnsSampler(1), Is.False);
            Assert.That(resource.OwnsSampler(8), Is.False);
            for (int i = 0; i < tex.Length; i++)
            {
                int owner = i == 1 ? 0 : i == 8 ? 3 : i;
                Assert.That(resource.Sampler(i), Is.EqualTo("sampler" + resource.Binding(owner)), "row " + i);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void JoinedDrawUsesOneSamplerPerStateEvenAtTheD3D11SlotLimit(bool linked)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64)) Assert.Ignore("Requires D3D.");
            // Fifteen independent samples plus one routed input fit in a
            // single D3D11 pixel shader only if its rows share a sampler.
            var names = Enumerable.Range(0, 15).Select(n => "_Layer" + n).ToArray();
            var fields = string.Join("\n", names.Select(n => n + " (\"Layer\", 2D) = \"white\" {}"));
            var declarations = string.Join("\n", names.Select(n => "Texture2D " + n + "; SamplerState sampler" + n + ";"));
            var expression = string.Join(" + ", names.Select(n => n + ".Sample(sampler" + n + ",input.uv).r"));
            string code = Source.Replace("    _MaskTex (", "    " + fields + "\n    _MaskTex (")
                .Replace("SamplerState sampler_MaskTex;", "SamplerState sampler_MaskTex;\n" + declarations)
                .Replace("_Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv).r",
                    "_TintVector * (.5 * _MaskTex.Sample(sampler_MaskTex, input.uv).r + (" + expression + ") / 32)");
            var shader = linked ? LinkedShader("(.5 * SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r + (" +
                expression + ") / 32)", declarations, properties: fields) : Fixture(code);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh = TwoQuads();
            var a = Own(new Material(shader));
            var b = Own(new Material(shader));
            for (int i = 0; i < names.Length; i++)
            {
                var image = Image(16, i + 2);
                a.SetTexture(names[i], image);
                b.SetTexture(names[i], image);
            }
            a.SetTexture("_MaskTex", Image(16, 92));
            b.SetTexture("_MaskTex", Image(32, 77));
            renderer.sharedMaterials = new[] { a, b };
            var expected = Pixels(mesh, false, a, b);
            var settings = new MeshOptimizationState { Scope = new OptimizationBuildScope { Root = root.transform }, MergeSlots = true };
            settings.RecordPermissions(renderer, MeshOptimizationPermissions.MaterialSlotReordering);
            var log = new List<string>();
            var result = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                settings, null, o => Own(o), log);
            Assert.That(result.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(renderer.sharedMaterials, Has.Length.EqualTo(1));
            CollectionAssert.AreEqual(expected, Pixels(renderer.sharedMesh, false, renderer.sharedMaterial));
        }

        [Test]
        public void LinkedProofSeparatesImplicitTextureDefaultsAndSamplerStateFromIdenticalShaderText()
        {
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r", "");
            var a = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(16, 3));
            var sources = new ShaderPropertyUsage();
            string Contract(Texture2D image)
            {
                var b = Own(new Material(a));
                b.SetTexture("_MaskTex", image);
                var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
                Assert.That(plan.TryAppend(b, out var issue), Is.True, issue);
                using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, linked: true);
                return new MaterialRowShader.LinkedProof(plan, rows).ResourceRestrictions;
            }

            string implicitDefault = Contract(null);
            var other = Image(16, 7);
            string matching = Contract(other);
            other.filterMode = other.filterMode == FilterMode.Point ? FilterMode.Bilinear : FilterMode.Point;
            string independent = Contract(other);
            Assert.That(implicitDefault, Is.Not.EqualTo(matching));
            Assert.That(implicitDefault, Is.Not.EqualTo(independent));
            Assert.That(independent, Is.Not.EqualTo(matching));
        }

        [TestCase("float4 _MaskTex_TexelSize;", " + _MaskTex_TexelSize.x", "derived texture property")]
        [TestCase("float4 _MaskTex_Custom_Input;", " + _MaskTex_Custom_Input.y", "derived texture property")]
        [TestCase("float4 _MaskTex_ST_Extra;", " + _MaskTex_ST_Extra.z", "derived texture property")]
        [TestCase("float4 extra(uint id : sv_PrimitiveId) { return id; }", "", "primitive identifier")]
        [TestCase("float4 extra(uint id : SV_PrimitiveID) { return id; }", "", "primitive identifier")]
        public void LinkedProofRejectsDrawIdsAndDerivedTextureProperties(string extra, string read, string reason)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64))
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var shader = LinkedShader("SAMPLE(_MaskTex, sampler_MaskTex, input.uv).r" + read, extra);
            var a = Own(new Material(shader)); var b = Own(new Material(a));
            a.SetTexture("_MaskTex", Image(16, 3)); b.SetTexture("_MaskTex", Image(32, 4));
            var sources = new ShaderPropertyUsage();
            var plan = new MaterialDrawContract(a, sources, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out var issue), Is.True, issue);
            var source = new MaterialProgramSource(shader, true);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, linked: true);
            var text = MaterialRowShader.Generate(source, plan, rows, new MaterialRowShader.Carrier(1));
            var e = Assert.Throws<InvalidOperationException>(() =>
                Own(SharedShaderConstantSource.ImportRows(shader, text, sources, BuildTarget.StandaloneWindows64,
                    new MaterialRowShader.LinkedProof(plan, rows))));
            StringAssert.Contains(reason, e.Message);
        }
        [Test]
        public void LinkedNumericReadsHonorMacroParametersOnAPerFieldBasis()
        {
            var shader = LinkedShader("MASK(_Power)", "#define MASK(_Power) (_Power + _TintVector.x)");
            var a = Own(new Material(shader));
            var b = Own(new Material(a));
            b.SetFloat("_Power", 0.37f);
            b.SetVector("_TintVector", new Vector4(0.4f, 0.5f, 0.6f, 0.7f));
            var plan = new MaterialDrawContract(a, new ShaderPropertyUsage(), new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(plan.TryAppend(b, out var issue), Is.True, issue);
            using var rows = new MaterialRowBindings(plan, MaterialMergeStrategy.MinimizeMaterialSlots, linked: true);
            var text = MaterialRowShader.Generate(new MaterialProgramSource(shader, true), plan, rows,
                new MaterialRowShader.Carrier(1));
            StringAssert.Contains("#define MASK(_Power) (_Power + ", text);
            StringAssert.DoesNotContain("_Power + _TintVector.x", text);
            StringAssert.DoesNotContain("MASK(_Power) *", text);
            StringAssert.Contains("float _Power;", text);
        }

        [Test]
        public void SignedLanesAreNeverReinterpretedAsUnorm()
        {
            const UnityEngine.Experimental.Rendering.GraphicsFormat signed =
                UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SNorm;
            if (!SystemInfo.IsFormatSupported(signed, UnityEngine.Experimental.Rendering.FormatUsage.Sample)) return;
            var texture = Own(new Texture2D(4, 4, signed, UnityEngine.Experimental.Rendering.TextureCreationFlags.None));
            texture.filterMode = FilterMode.Point;
            texture.LoadRawTextureData(new byte[64]);
            texture.Apply(false);
            Assert.That(TexturePayload.Compact(texture, 1, true), Is.Null);
        }
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void TextureRowsShareTheSameImageAcrossDistinctMaterialIndices(bool sameSize, bool explicitLevel)
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            if (!SharedShaderConstantSource.SupportedTarget(target) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires a desktop Direct3D 11 device.");
            var shader = Fixture(explicitLevel ? Source.Replace("_MaskTex.Sample(sampler_MaskTex, input.uv)",
                "_MaskTex.SampleLevel(sampler_MaskTex, input.uv, 0.0)") : Source);
            var a = Own(new Material(shader)); var b = Own(new Material(shader)); var c = Own(new Material(shader));
            a.SetTexture("_MaskTex", Image(16, 23));
            b.SetTexture("_MaskTex", Image(sameSize ? 16 : 32, 182));
            c.SetTexture("_MaskTex", a.GetTexture("_MaskTex"));
            a.SetVector("_TintVector", new Vector4(.4f, .1f, .23f, 1));
            b.SetVector("_TintVector", new Vector4(1, 0, .59f, 1));
            c.SetVector("_TintVector", new Vector4(0, .8f, .1f, 1));
            var inputs = new ShaderPropertyUsage();
            var contract = new MaterialDrawContract(a, inputs, new HashSet<string>(), new VrcFallbackPropertyContract());
            Assert.That(contract.TryAppend(b, out var reason), Is.True, reason);
            Assert.That(contract.TryAppend(c, out reason), Is.True, reason);
            using var table = new MaterialRowBindings(contract, MaterialMergeStrategy.MinimizeMaterialSlots);
            var resource = table.Textures["_MaskTex"];
            Assert.That(resource.Images.Length, Is.EqualTo(2));
            Assert.That(resource.SingleRead, Is.False);
            var source = MaterialRowShader.Generate(new MaterialProgramSource(shader), contract, table, default);
            var generated = Own(SharedShaderConstantSource.ImportRows(shader, source, inputs, target));
            var material = Own(Object.Instantiate(a)); material.shader = generated; table.Bind(material);
            StringAssert.DoesNotContain("Texture2DArray", source);
            Assert.That(material.GetTexture(resource.Binding(0)), Is.SameAs(a.GetTexture("_MaskTex")));
            Assert.That(material.GetTexture(resource.Binding(1)), Is.SameAs(b.GetTexture("_MaskTex")));
            var mesh = TwoQuads();
            var expected = Draw(mesh, b, c);
            mesh.colors32 = Enumerable.Range(0, 8).Select(i => new Color32(255, 255, 255, (byte)(1 + i / 4))).ToArray();
            var indices = mesh.triangles;
            mesh.subMeshCount = 1; mesh.SetTriangles(indices, 0);
            CollectionAssert.AreEqual(expected, Draw(mesh, material));
        }
        [Test]
        public void WorkerLayoutRetainsInputsOutputsResourcesAndMalformedContainers()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Requires D3DCompiler.");
            const UnityEditor.Rendering.ShaderType stage = UnityEditor.Rendering.ShaderType.Vertex;
            const string code = @"Texture2D<float4> _Tex;
                float4 Scale;
                float4 Vertex(float4 v : POSITION, out float2 o : TEXCOORD0) : SV_Position
                {
                    o = v.xy;
                    return v * Scale * _Tex.Load(int3(0, 0, 0));
                }";
            string Layout(string program) => D3DVariantLayout.Compile(program, "Vertex", stage);
            var format = Layout(code);
            Assert.That(format, Is.Not.Null);
            Assert.That(Layout(code.Replace("v * Scale", "(v + 2) * Scale")), Is.EqualTo(format));
            foreach (var change in new[] {
                code.Replace("POSITION", "TEXCOORD4"), code.Replace("TEXCOORD0", "TEXCOORD1"),
                code.Replace("_Tex", "_Other"), code.Replace("Scale", "Other") })
            {
                var modified = Layout(change);
                Assert.That(modified, Is.Not.Null);
                Assert.That(modified, Is.Not.EqualTo(format));
            }
            Assert.That(D3DShaderInputs.TryCompileBytecode(code, "Vertex", stage, out var data, out string message), Is.True, message);
            Assert.That(D3DVariantLayout.Fingerprint(data, UnityEditor.Rendering.ShaderType.Fragment), Is.Null);
            Assert.That(D3DVariantLayout.Fingerprint(data.Take(32).ToArray(), stage), Is.Null);
            BitConverter.GetBytes(int.MaxValue).CopyTo(data, 32);
            Assert.That(D3DVariantLayout.Fingerprint(data, stage), Is.Null);
        }

        [Test]
        public void EveryNewLayoutTierAndCompilerFailureGetsANativeCheckOnTheEditorThread()
        {
            int thread = Environment.CurrentManagedThreadId;
            int calls = 0;
            var native = new List<string>();
            string Compile(string code)
            {
                Assert.That(Environment.CurrentManagedThreadId, Is.Not.EqualTo(thread));
                System.Threading.Interlocked.Increment(ref calls);
                if (code == "fail") throw new InvalidOperationException();
                return code == "unknown" ? null : code;
            }
            using var checks = new D3DVariantChecks((names, tier) =>
            {
                Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(thread));
                native.Add(names[0]);
            }, Compile, 2);
            var programs = new[] { "same", "same", "new", "fail", "unknown", "unknown", "same" };
            int proofs = 0;
            for (int i = 0; i < programs.Length; i++)
            {
                if (i == 5) checks.Finish(); // A previous compiler failure must be retried.
                checks.Enqueue(programs[i], new[] { i.ToString() },
                    i == 6 ? UnityEngine.Rendering.GraphicsTier.Tier2 : UnityEngine.Rendering.GraphicsTier.Tier1, code =>
                    {
                        System.Threading.Interlocked.Increment(ref proofs);
                        return new string(code.ToCharArray());
                    });
            }
            checks.Finish();
            Assert.That(proofs, Is.EqualTo(7));
            Assert.That(calls, Is.EqualTo(5));
            CollectionAssert.AreEqual(new[] { "0", "2", "3", "4", "5", "6" }, native);
        }
        [TestCase(false)]
        [TestCase(true)]
        public void AbsentColorIsReusableOnlyWhenItsDefaultCannotBeObserved(bool read)
        {
            if (!SharedShaderConstantSource.SupportedTarget(BuildTarget.StandaloneWindows64) ||
                SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                Assert.Ignore("Requires desktop D3D11.");
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var source = Source.Replace("struct Attributes {", "struct Attributes { float4 tint : COLOR;");
            if (read) source = source.Replace("o.uv = input.uv;", "o.uv = input.uv + input.tint.ag;");
            var shader = Fixture(source);
            var first = Own(new Material(shader));
            first.SetVector("_TintVector", new Vector4(1, 0, .5f, 1));
            first.SetTexture("_MaskTex", Image(8, 19));
            var second = Own(new Material(first));
            second.SetVector("_TintVector", new Vector4(0, 1, .25f, 1));
            var renderer = root.AddComponent<MeshRenderer>();
            var filter = root.AddComponent<MeshFilter>();
            var mesh = filter.sharedMesh = TwoQuads();
            renderer.sharedMaterials = new[] { first, second };
            var expected = Draw(mesh, first, second);
            var log = new List<string>();
            var changes = MaterialDrawOptimization.Apply(Observe(root), MaterialMergeStrategy.MinimizeMaterialSlots,
                null, null, asset => Own(asset), log);
            Assert.That(changes.Count, Is.EqualTo(1), string.Join("\n", log));
            Assert.That(filter.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord7), Is.EqualTo(read));
            Assert.That(filter.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color), Is.EqualTo(!read));
            Assert.That(mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color), Is.False);
            CollectionAssert.AreEqual(expected, Draw(filter.sharedMesh, renderer.sharedMaterials));
        }
    }
}
