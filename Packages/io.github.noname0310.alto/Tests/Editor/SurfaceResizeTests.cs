using System.Collections.Generic;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class MaterialDrawTests
    {
        [TestCase("float a = _Albedo.Load(p);", true)]
        [TestCase("float a = (_Albedo)\n.Load(p);", true)]
        [TestCase("float a = texelFetchOffset((_Albedo), uv, 2, offset);", true)]
        [TestCase("float a = _Albedo.Sample(s, float2(1,2), int2(3,2));", true)]
        [TestCase("float a = _Albedo.Sample(s, float2(1,2));", false)]
        [TestCase("float a = _Albedo.SampleBias(s,uv,bias,int2(2,1));", true)]
        [TestCase("float a = _Albedo.SampleGrad(s,uv,dx,dy);", false)]
        [TestCase("float a = _Albedo.GatherRed(s,uv);", true)]
        [TestCase("float4 c = _Albedo.Sample(s,uv); return c[0];", false)]
        [TestCase("Texture2D alias=(_Albedo); float a = alias.GetDimensions(w,h);", true)]
        [TestCase("#define TEMP (_Albedo)\nfloat a = TEMP.Load(p);", true)]
        [TestCase("#define ACCESS(t,p) (t).Load(p)\nfloat a = ACCESS((_Albedo),uv);", true)]
        [TestCase("float a = LOAD_TEXTURE2D(\n_Albedo, uv);", true)]
        [TestCase("float a = _Albedo.SampleLevel(s, uv, lod);", true)]
        [TestCase("_Albedo.GetDimensions(w,h);", true)]
        [TestCase("float a = LOAD_TEXTURE2D(_Albedo, uv);", true)]
        [TestCase("float a = _Albedo[p];", true)]
        [TestCase("float4 _Albedo_TexelSize; float a = _Albedo_TexelSize.x;", true)]
        [TestCase("float4 _Albedo_TexelSize; float a = _Albedo.Sample(s, uv);", false)]
        [TestCase("float a = _Other.Load(p); float4 b = tex2D(_Albedo, uv);", false)]
        [TestCase("#define FETCH(t,p) t.Load(p)\nfloat a = FETCH(_Albedo,p);", true)]
        [TestCase("#define GET(p,x) x[p]\n#define PROXY(t,uv) GET(uv,t)\nfloat a = PROXY(_Albedo,p);", true)]
        [TestCase("float4 Read(float2 p,Texture2D t){return t.Load(p);}\nfloat a = Read(uv,_Albedo);", true)]
        [TestCase("float4 Read(Texture2D t){return t.Load(p);}\nfloat4 Fetch(Texture2D t){return t.Sample(s,uv);}\nfloat a = Read(_Data);float4 b = Fetch(_Albedo);", false)]
        public void SurfaceResizeVetoesKnownTexelReads(string body, bool veto)
        {
            Assert.That(new TextureDimensionReads(body).Contains("_Albedo"), Is.EqualTo(veto));
        }

        [TestCase("#pragma vertex deform\nfloat4 deform() : SV_Position { return _Image.SampleLevel(s,uv,0); }", true)]
        [TestCase("#pragma vertex face\nfloat4 edge(){return _Image.SampleGrad(s,uv,dx,dy);} float4 face(){return edge();}", true)]
        [TestCase("#pragma vertex vert\n#define READ() _Image.Load(p)\nfloat4 vert(){return READ();}", true)]
        [TestCase("#pragma surface surf Standard vertex:bend\nvoid bend(inout Input i) { i.p += tex2Dlod(_Image, data); }", true)]
        [TestCase("#pragma domain bend\n#define MAP _Image\nvoid bend(){float4 x=MAP.Load(p);}", true)]
        [TestCase("#pragma geometry g\nTexture2D a = _Image; void g(){ if (b) { outp += a.Load(uv); } }", true)]
        [TestCase("#pragma vertex v\n#pragma fragment f\nTexture2D _Image; void v() {} float4 f(){return _Image.Load(p);}", false)]
        [TestCase("#pragma vertex v\n#define FRAG(t) t.Sample(s, uv)\nfloat4 v(){return uv * _Image_ST;} float4 f(){return FRAG(_Image);}", false)]
        [TestCase("#pragma vertex v\nvoid v(){ if (ok) { flow(); } } float4 f(){if(ok){return _Image.Sample(s,uv);}}", false)]
        [TestCase("#pragma vertex v\nvoid v(){ for(int j=0;j<8;++j){doSomething(j);} } void f(){for(int i=0;i<4;i++){pack(_Image,i);}}", false)]
        [TestCase("#pragma vertex v\nvoid v(){while(ready){step();}} void f(){while(active){sample(_Image);}}", false)]
        [TestCase("#pragma vertex v\nvoid v(){switch(x){case 0: break;}} void f(){switch(y){case 1: sample(_Image);break;}}", false)]
        [TestCase("#pragma vertex v\n#define STEP(x) if(x)\nvoid v(){STEP(b){point++;}} void f(){STEP(active){sample(_Image);}}", false)]
        [TestCase("#pragma vertex v\nvoid fs(){return _Image.Load(uv);} void v(){float fs=0;}", false)]
        [TestCase("#pragma vertex v\nvoid v(){ if (test()) { if (b) { int i=0; } }} void f(){if(test()){mask(_Image);}}", false)]
        [TestCase("#pragma vertex v\nvoid v(){ if (x) { do {uv += _Image.Load(p);} while(check);} }", true)]
        [TestCase("#pragma vertex v\n#define LOAD fetch\nfloat4 fetch(){return _Image.SampleGrad(s,uv,gx,gy);} float4 v(){return LOAD();}", true)]
        [TestCase("#pragma hull HS\nfloat4 PatchFn(){return _Image.SampleLevel(s,uv,0);}\n[patchconstantfunc(\"PatchFn\")] float4 HS(){return 0;}",true)]
        [TestCase("#pragma hull HS\nfloat4 Unused(){return _Image.Load(uv);}\n[patchconstantfunc(\"PatchFn\")] float4 HS(){return 0;}",false)]
        [TestCase("#pragma surface surf Standard tessellate:fn\nfloat4 fn(){return _Image.Load(p);}", true)]
        [TestCase("#pragma vertex vs\nTexture2D tex=((_Image)); float4 vs(){return tex.Load(p);}", true)]
        [TestCase("#pragma vertex vs\n#define CALL(fn) fn()\nfloat4 helper(){return _Image.Load(p);} float4 vs(){return CALL(helper);}", true)]
        [TestCase("#pragma vertex vs\n#define UV(p, key) ((p) * key ## _ST.xy + key ## _ST.zw)\nfloat4 vs(){return UV(float2(u,v), _Image);}", false)]
        [TestCase("#pragma vertex vs\n#define BOTH(key) (key ## _ST * key.Load(p))\nfloat4 vs(){return BOTH(_Image);}", true)]
        [TestCase("#pragma vertex vs\n#define SIZE(n) (n ## _TexelSize)\nfloat4 vs(){return SIZE(_Image);}", true)]
        [TestCase("#pragma vertex vs\n#define ARG(n, _ST) n ## _ST\nfloat4 vs(){return ARG(_Image,);}", true)]
        [TestCase("#pragma vertex vs\n#define UV(k) k ## _ST\nfloat4 vs(){return UV(_Image)+_Image.Load(p);}", true)]
        [TestCase("#pragma vertex vs\n#define UV(k) k ## _ST\n#define _Image_ST _Image.Load(p)\nfloat4 vs(){return UV(_Image);}", true)]
        [TestCase("#pragma vertex vs\n#if TEX_READ\n#define UV(k) k.SampleLevel(s,uv,0)\n#else\n#define UV(k) k ## _ST\n#endif\nfloat4 vs(){return UV(_Image);}", true)]
        [TestCase("#pragma vertex vs\n#include \"UnityCG.cginc\"\nfloat4 vs(){return TRANSFORM_TEX(uv, _Image);}",false)]
        [TestCase("#pragma vertex vs\n#include \"UnityCG.cginc\"\n#undef TRANSFORM_TEX\n#define TRANSFORM_TEX(uv,t) t.Load(p)\nfloat4 vs(){return TRANSFORM_TEX(uv,_Image);}", true)]
        public void SurfaceResizeRecognizesGeometryInputsAcrossStages(string body, bool veto)
        {
            Assert.That(new TextureDimensionReads(body).GeometryUses("_Image"), Is.EqualTo(veto));
        }

        [TestCase("0", true)]
        [TestCase("0.0f", true)]
        [TestCase("1", false)]
        [TestCase("1 - 1", false)]
        [TestCase("input.uv.x", false)]
        public void SurfaceResizeClassifiesOnlyExplicitBaseSamples(string expression, bool expected)
        {
            var shader = Fixture(Source.Replace("_MaskTex.Sample(sampler_MaskTex, input.uv)",
                "_MaskTex.SampleLevel(sampler_MaskTex, input.uv," + expression + ")"));
            var reads = new TextureSamplingAnalysis(new MaterialProgramSource(shader));
            Assert.That(reads.Reads("_MaskTex"), Is.EqualTo(TextureSampling.ExplicitMip));
            Assert.That(reads.BaseLevel("_MaskTex",_ => false), Is.EqualTo(expected));
        }

        [TestCase("z", true)]
        [TestCase("z + 1", false)]
        [TestCase("1", false)]
        public void SurfaceResizeRechecksEveryMacroAndMaterial(string level, bool accepted)
        {
            var source = Source.Replace("float _Power;", "float _Power;\n" +
                "#if defined(SHADER_API_D3D11)\n#define ROUTE(t,s,u,z) t.SampleLevel(s,u,z)\n" +
                "#else\n#define ROUTE(t,s,u,z) tex2Dlod(t,float4(u,0," + level + "))\n#endif\n")
                .Replace("_Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv)",
                    "_TintVector * ROUTE(_MaskTex,sampler_MaskTex,input.uv,_Power)");
            var shader = Fixture(source);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var low = Own(new Material(shader));
            var high = Own(new Material(shader));
            low.SetFloat("_Power",0);
            high.SetFloat("_Power",2);
            var shared = Image(64, 71, true, true);
            low.SetTexture("_MaskTex",shared);
            high.SetTexture("_MaskTex",shared);
            renderer.sharedMaterials = new[] { low, high };
            var view = new AvatarMaterialAnalysis(Observe(root));
            Assert.That(view.Sampling(low,"_MaskTex"), Is.EqualTo(TextureSampling.ExplicitMip));
            Assert.That(view.ReadsOnlyBaseLevel(low,"_MaskTex"), Is.EqualTo(accepted));
            Assert.That(view.ReadsOnlyBaseLevel(high,"_MaskTex"), Is.False);
            Assert.That(new MaterialTextureReplacements(view, null).CanResizeSurface(shared),Is.False);
        }

        [TestCase("", 0f, true)]
        [TestCase("\"_SceneCopy\"", 0f, true)]
        [TestCase("\"_SceneCopy\"", 0.001f, false)]
        [TestCase("\"_SceneCopy\"", 2f, false)]
        [TestCase("\"_MaskTex\"", 0f, false)]
        [TestCase("\"_Power\"", 0f, false)]
        [TestCase("Name \"COPY\"", 0f, false)]
        [TestCase("\"_SceneCopy\"", 0f, false, "load")]
        [TestCase("\"_SceneCopy\"", 0f, false, "offset")]
        [TestCase("\"_SceneCopy\"", 0f, false, "override")]
        [TestCase("\"_SceneCopy\"", 0f, false, "shared")]
        [TestCase("\"_SceneCopy\"", 0f, false, "vertex")]
        public void SurfaceResizeSeparatesScreenCaptureFromProvenMipReads(
            string grab, float level, bool expected, string extra = "")
        {
            // Force the same linked-program path as shaders with shared macros.
            var code = Source.Replace("SubShader {", "SubShader {\n GrabPass { " + grab + " }")
                .Replace("#pragma target", "#define JOIN(a,b) a ## b\n    #pragma target")
                .Replace("_Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv)",
                    "_TintVector * _MaskTex.SampleLevel(sampler_MaskTex, input.uv, _Power)");
            if (extra == "load") code = code.Replace("return _TintVector",
                "if(input.uv.x<0.2) return _MaskTex.Load(int3(1,1,0));\n        return _TintVector");
            if (extra == "offset") code = code.Replace("input.uv, _Power)", "input.uv, _Power, int2(1,0))");
            if (extra == "vertex") code = code.Replace("o.position = input.position;",
                "o.position = input.position + _MaskTex.SampleLevel(sampler_MaskTex,input.uv,0);");
            var shader = Fixture(code);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var image = Image(64, 28, true, true);
            var material = Own(new Material(shader));
            material.SetTexture("_MaskTex", image);
            material.SetFloat("_Power", level);
            if (extra == "shared")
            {
                var second = Own(new Material(material));
                second.SetFloat("_Power", 2);
                renderer.sharedMaterials = new[] { material, second };
            }
            else renderer.sharedMaterial = material;
            if (extra == "override")
            {
                var block = new MaterialPropertyBlock();
                block.SetFloat("_Power", 1);
                renderer.SetPropertyBlock(block);
            }

            var inputs = Observe(root);
            var view = new AvatarMaterialAnalysis(inputs);
            var changes = new MaterialTextureReplacements(view, null);
            Assert.That(changes.CanResizeSurface(image), Is.EqualTo(expected));
            Assert.That(inputs.DrawSource(shader, MaterialMergeStrategy.MinimizeMaterialSlots).Issue, Is.Not.Null);
            Assert.That(view.Sampling(material, "_MaskTex"), Is.EqualTo(TextureSampling.Unknown));
            Assert.That(view.ReadsOnlyBaseLevel(material, "_MaskTex"), Is.False);
        }

        [TestCase(1, false, false, true)]
        [TestCase(0, false, false, true)]
        [TestCase(1, true, false, false)]
        [TestCase(0, true, false, false)]
        [TestCase(1, false, true, false)]
        [TestCase(0, false, true, false)]
        [TestCase(0, false, false, false, true)]
        public void SurfaceResizeChecksExplicitLevelsThroughMaterialSwaps(
            int slot, bool shared, bool animateLod, bool canResize, bool unknownReference = false)
        {
            var source = Source.Replace("_Power * _TintVector * _MaskTex.Sample(sampler_MaskTex, input.uv)",
                    "_TintVector * _MaskTex.SampleLevel(sampler_MaskTex, input.uv, _Power)");
            var shader = Fixture(source);
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var child = new GameObject("Child");
            child.transform.SetParent(root.transform);
            var renderer = child.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var low = Own(new Material(shader));
            var alternate = Own(new Material(shader));
            var high = Own(new Material(shader));
            low.SetFloat("_Power", 0);
            alternate.SetFloat("_Power", 0);
            high.SetFloat("_Power", 2);
            var image = Image(64, 71, true, true);
            low.SetTexture("_MaskTex", image);
            high.SetTexture("_MaskTex", shared ? image : Image(64, 97, true, true));
            alternate.SetTexture("_MaskTex", Image(64, 60, true, true));
            renderer.sharedMaterials = new[] { low, alternate };
            var clip = Own(new AnimationClip());
            var binding = EditorCurveBinding.PPtrCurve("Child", typeof(SkinnedMeshRenderer), $"m_Materials.Array.data[{slot}]");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[] {
                new ObjectReferenceKeyframe { time = 0, value = renderer.sharedMaterials[slot] },
                new ObjectReferenceKeyframe { time = 1, value = high } });
            if (unknownReference)
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(
                    "Child", typeof(SkinnedMeshRenderer), "m_Mesh"), new[] {
                        new ObjectReferenceKeyframe { time = 0, value = renderer.sharedMesh } });
            if (animateLod)
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Child", typeof(SkinnedMeshRenderer), "material._Power"),
                    AnimationCurve.Linear(0, 0, 1, 1));
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Swap");
            var machine = Own(controller.layers[0].stateMachine);
            Own(machine.AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders, _ => true, null, BuildTarget.StandaloneWindows64);
            var view = new AvatarMaterialAnalysis(inputs);
            Assert.That(view.Sampling(low, "_MaskTex"), Is.EqualTo(TextureSampling.ExplicitMip));
            var changes = new MaterialTextureReplacements(view, new List<string>());
            Assert.That(inputs.Uses.Swaps, Has.Count.EqualTo(1));
            // Exercise both cache orders. A conditional proof cannot leak
            // into mesh analyses that require a stable renderer-wide value.
            var constants = inputs.Index.MaterialInputs;
            if (slot == 0) Assert.That(constants.ConstantUniforms(renderer, low), Is.Empty);
            var can = changes.CanResizeSurface(image);
            // Swapping a mesh invalidates the slot-to-geometry association,
            // but does not write the scalar on either material.
            Assert.That(changes.TryGetSurfaceFloat(low, "_Power", out _), Is.EqualTo(!animateLod));
            var baseOnly = view.ReadsOnlyBaseLevel(low, "_MaskTex");
            Assert.That(constants.ConstantUniforms(renderer, low), Is.Empty);
            Assert.That(view.ReadsOnlyBaseLevel(high, "_MaskTex"), Is.False);
            Assert.That(can, Is.EqualTo(canResize));
            Assert.That(baseOnly, Is.EqualTo(!animateLod && !unknownReference));
            var positions = new List<int> { 42 };
            Assert.That(view.TryGetMeshSlots(renderer, high, positions), Is.EqualTo(!unknownReference));
            Assert.That(positions, Is.EqualTo(unknownReference ? new int[0] : new[] { slot }));
            Assert.That(view.TryGetMeshSlots(renderer, low, positions), Is.EqualTo(!unknownReference));
            Assert.That(positions, Is.EqualTo(unknownReference ? new int[0] : new[] { 0 }));
        }

        [TestCase("", true)]
        [TestCase("#undef TRANSFORM_TEX\n#define TRANSFORM_TEX(v,t) ((v) + t.Load(int3(0,0,0)).xy)", false)]
        [TestCase("#undef TRANSFORM_TEX\n#define TRANSFORM_TEX(v,t) t.Load(int3(0,0,0)).xy", false)]
        public void SurfaceResizeSeparatesTheEngineScaleOffsetFromTextureReads(string overrideCode, bool filtered)
        {
            var shader = Fixture(Source.Replace("    float _Power;",
                "#include \"UnityCG.cginc\"\n" + overrideCode + "\nfloat4 _MaskTex_ST;\nfloat _Power;")
                .Replace("o.uv = input.uv;", "o.uv = TRANSFORM_TEX(input.uv, _MaskTex);"));
            var reads = new TextureSamplingAnalysis(new MaterialProgramSource(shader));
            Assert.That(reads.Reads("_MaskTex"), Is.EqualTo(filtered ? TextureSampling.Filtered : TextureSampling.Unknown));
        }

        [TestCase(false, false, false, true)]
        [TestCase(true, false, false, false)]
        [TestCase(false, true, false, false)]
        [TestCase(false, false, true, false)]
        public void SurfaceResizeRetainsParticleBindingsAndHonorsEveryConsumer(
            bool flipbook, bool outside, bool blockWritesTexture, bool expected)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var mesh = root.AddComponent<SkinnedMeshRenderer>();
            mesh.sharedMesh = TwoQuads();
            var child = new GameObject("Effect");
            child.transform.SetParent(root.transform);
            var system = child.AddComponent<ParticleSystem>();
            var particles = system.GetComponent<ParticleSystemRenderer>();
            var sheet = system.textureSheetAnimation;
            sheet.enabled = flipbook;
            var source = Image(64, 28, true, true);
            var mat = Own(new Material(Fixture()));
            mat.SetTexture("_MaskTex", source);
            mesh.sharedMaterial = particles.sharedMaterial = mat;
            var block = new MaterialPropertyBlock();
            if (blockWritesTexture) block.SetTexture("_MaskTex", Texture2D.blackTexture);
            else block.SetFloat("_Unrelated", 3);
            particles.SetPropertyBlock(block);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController>(), null, null);
            var inputs = new MaterialOutputInputs(root, snapshot, facts.Shaders,
                r => !outside || r != particles, null, BuildTarget.StandaloneWindows64);
            var view = new AvatarMaterialAnalysis(inputs);
            var changes = new MaterialTextureReplacements(view, new List<string>());
            Assert.That(view.IsProtected(mat), Is.True);
            Assert.That(changes.CanReplace(source), Is.False);
            Assert.That(changes.CanResizeSurface(source), Is.EqualTo(expected));
            var reduced = Own(TextureMipChain.Read(source).CopyFrom(1));
            Assert.That(TextureMipChain.EnableStreaming(reduced, source.streamingMipmapsPriority), Is.True);
            Assert.That(changes.TryResizeSurface(source, reduced), Is.EqualTo(expected));
            Assert.That(particles.sharedMaterial, Is.SameAs(mat));
            Assert.That(mat.GetTexture("_MaskTex"), Is.SameAs(source));
        }

        [TestCase("material._MaskTex_ST.x", true)]
        [TestCase("material._MaskTex_ST.w", true)]
        [TestCase("material._MainTex_ST.x", false)]
        public void SurfaceDensityRequiresStableTilingButNativeCopiesKeepTheTransform(string property, bool changes)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var child = new GameObject("Child");
            child.transform.SetParent(root.transform);
            var renderer = child.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var mat = Own(new Material(Fixture()));
            mat.SetTexture("_MaskTex", Image(64, 35, true, true));
            renderer.sharedMaterial = mat;
            var clip = Own(new AnimationClip());
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(
                "Child", typeof(SkinnedMeshRenderer), property), AnimationCurve.Linear(0, 2, 1, .1f));
            var controller = Own(new UnityEditor.Animations.AnimatorController());
            controller.AddLayer("Transform");
            Own(Own(controller.layers[0].stateMachine).AddState("Run")).motion = clip;
            var copy = new CloneContext(GenericPlatformAnimatorBindings.Instance).Clone(controller);
            var facts = new OptimizationAnalysis();
            var snapshot = facts.Avatar(root, new Dictionary<object, VirtualAnimatorController> { [new object()] = copy }, null, null);
            var view = new AvatarMaterialAnalysis(new MaterialOutputInputs(root, snapshot, facts.Shaders,
                _ => true, null, BuildTarget.StandaloneWindows64));
            Assert.That(view.MayChangeTexture(mat, "_MaskTex"), Is.False);
            Assert.That(view.MayChangeTexture(mat, "_MaskTex", includeTransform: true), Is.EqualTo(changes));
            var surfaces = new MaterialTextureReplacements(view, new List<string>());
            Assert.That(surfaces.TryGetSurfaceTiling(mat, "_MaskTex", out _), Is.EqualTo(!changes));
        }

        [TestCase(-1, "_MainTex_ST", false)]
        [TestCase(0, "_MainTex_ST", false)]
        [TestCase(1, "_MainTex_ST", false)]
        [TestCase(1, "_Other_ST", true)]
        [TestCase(-1, "_Other_ST", true)]
        public void SurfaceDensityChecksTilingIndependentlyOfSlotAssignments(int slot, string property, bool stable)
        {
            var root = Own(new GameObject("Root"));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var mat = Own(new Material(Fixture()));
            mat.SetTexture("_MainTex", Image(64, 41, true, true));
            mat.SetTextureScale("_MainTex", new Vector2(-3, 5));
            renderer.sharedMaterials = new[] { mat, mat };
            var block = new MaterialPropertyBlock();
            block.SetVector(property, Vector4.one);
            if (slot < 0) renderer.SetPropertyBlock(block);
            else renderer.SetPropertyBlock(block, slot);
            var view = new AvatarMaterialAnalysis(Observe(root));
            var surfaces = new MaterialTextureReplacements(view, new List<string>());
            var positions = new List<int> { 6 };
            Assert.That(view.TryGetMeshSlots(renderer, mat, positions), Is.False);
            Assert.That(surfaces.TryGetSurfaceMeshSlots(renderer, mat, positions), Is.True);
            CollectionAssert.AreEqual(new[] { 0, 1 }, positions);
            Assert.That(surfaces.TryGetSurfaceTiling(mat, "_MainTex", out Vector2 scale), Is.EqualTo(stable));
            Assert.That(scale, Is.EqualTo(stable ? new Vector2(-3, 5) : Vector2.zero));
            Assert.That(surfaces.TryGetSurfaceTiling(mat, "_Power", out _), Is.False);
            Assert.That(surfaces.TryGetSurfaceTiling(mat, "_Absent", out _), Is.False);
            Assert.That(view.IsProtected(mat), Is.True);
            Assert.That(view.MayChangeTexture(mat, "_MainTex", true), Is.True);
        }

        [TestCase(-1, true)]
        [TestCase(0, true)]
        [TestCase(1, true)]
        [TestCase(-1, false)]
        [TestCase(0, false)]
        [TestCase(1, false)]
        public void SurfaceFloatsDisambiguatePropertyBlocksWithoutGrantingRewritePermission(int slot, bool relevant)
        {
            var root = Own(new GameObject("Root"));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var mat = Own(new Material(Fixture()));
            mat.SetFloat("_Power", .35f);
            renderer.sharedMaterials = new[] { mat, mat };
            var block = new MaterialPropertyBlock();
            block.SetFloat(relevant ? "_Power" : "_Unrelated", .8f);
            if (slot == -1) renderer.SetPropertyBlock(block);
            else renderer.SetPropertyBlock(block, slot);
            var view = new AvatarMaterialAnalysis(Observe(root));
            var changes = new MaterialTextureReplacements(view, new List<string>());
            Assert.That(changes.TryGetSurfaceFloat(mat, "_Power", out float value), Is.EqualTo(!relevant));
            if (!relevant) Assert.That(value, Is.EqualTo(.35f));
            Assert.That(changes.TryGetSurfaceFloat(mat, "_MainTex", out _), Is.False);
            Assert.That(changes.TryGetSurfaceFloat(mat, "_Absent", out _), Is.False);
            Assert.That(view.IsProtected(mat), Is.True);
            Assert.That(view.Input(renderer, "_Power"), Is.EqualTo(MaterialInputKind.Unknown));
        }

        [TestCase(-1,false,false,true)]
        [TestCase(0,false,false,true)]
        [TestCase(1,false,false,true)]
        [TestCase(0,true,false,false)]
        [TestCase(-1,true,false,false)]
        [TestCase(1,true,false,false)]
        [TestCase(-1,false,true,false)]
        public void SurfaceResizeChecksEveryOverrideAndHardExclusion(int slot, bool overrides, bool excluded, bool expected)
        {
            var root = Own(new GameObject("Root"));
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = TwoQuads();
            var mat = Own(new Material(Fixture()));
            var source = Image(64, 51, true, true);
            mat.SetTexture("_MainTex", source);
            renderer.sharedMaterials = new[] { mat, mat };
            var block = new MaterialPropertyBlock();
            if (overrides) block.SetTexture("_MainTex", Texture2D.blackTexture);
            else block.SetFloat("_Unrelated", 1);
            if (slot == -1) renderer.SetPropertyBlock(block);
            else renderer.SetPropertyBlock(block, slot);
            var view = new AvatarMaterialAnalysis(Observe(root, m => excluded && m == mat));
            var changes = new MaterialTextureReplacements(view, new List<string>());
            Assert.That(changes.TryGetSurfaceMeshSlots(renderer, mat, new List<int>()), Is.EqualTo(!excluded));
            Assert.That(changes.TryGetSurfaceTiling(mat, "_MainTex", out _), Is.EqualTo(expected));
            Assert.That(changes.CanReplace(source), Is.False);
            Assert.That(changes.CanResizeSurface(source), Is.EqualTo(expected));
            Assert.That(view.IsProtected(mat), Is.True);
            Assert.That(changes.TryResizeSurface(source, source), Is.False);
            Assert.That(changes.TryResizeSurface(source, Image(32, 30, true, true)), Is.False);
            var smaller = Own(TextureMipChain.Read(source).CopyFrom(1));
            Assert.That(TextureMipChain.EnableStreaming(smaller, source.streamingMipmapsPriority), Is.True);
            Assert.That(changes.TryResizeSurface(source, smaller), Is.EqualTo(expected));
            Assert.That(changes.CanResizeSurface(source), Is.False);
            Assert.That(mat.GetTexture("_MainTex"), Is.SameAs(source));
        }
    }
}
