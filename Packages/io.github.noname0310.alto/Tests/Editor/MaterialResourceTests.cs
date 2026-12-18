using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.ParameterPolicy;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private Material ResourceMaterial(Renderer target)
        {
            var shader = Shader.Find("Hidden/Noname/MaterialResourceProof"); Assert.That(shader, Is.Not.Null);
            var material = Track(new Material(shader)); target.sharedMaterial = material;
            var texture = Track(new Texture2D(4, 4));
            foreach (string name in material.GetTexturePropertyNames()) material.SetTexture(name, texture);
            return material;
        }

        private int RemoveResources(Dictionary<object, VirtualAnimatorController> entries, Func<Renderer, bool> eligible = null,
            Func<Material, bool> preserved = null, List<string> messages = null)
            => UnusedMaterialResources.Apply(root, entries, null, BuildTarget.StandaloneWindows64, eligible, preserved,
                asset => Track(asset), messages ?? new());

        [TestCase("_ALTODead", false)] [TestCase("_ALTOConditional", false)]
        [TestCase("_ALTOTransform", false)] [TestCase("_ALTOSize", true)]
        [TestCase("_ALTOLoad", true)] [TestCase("_ALTODimensions", true)]
        [TestCase("_ALTOSampler", true)] [TestCase("_ALTOOther", true)]
        [TestCase("_ALTOGlobal", true)] [TestCase("_MainTex", true)]
        public void MaterialResourcesCoverSamplingLoadsDimensionsSharedSamplersAndDerivedInputs(string property, bool retained)
        {
            RequireD3DAnalysis(); Mesh("Timing"); var material = ResourceMaterial(renderer);
            var sources = new ShaderPropertyUsage();
            string reason = UnusedMaterialResources.RetentionReason(material,
                UnusedMaterialResources.Textures(material).Single(t => t.Property == property), new[] { renderer }, FrameIndex(), sources,
                new VrcFallbackPropertyContract(), BuildTarget.StandaloneWindows64, new HashSet<string>());
            Assert.That(reason != null, Is.EqualTo(retained), property + ": " + reason);
        }

        [TestCase(false)] [TestCase(true)]
        public void MaterialResourcesKeepAnimatedGatesAcrossAllUsers(bool animated)
        {
            RequireD3DAnalysis(); var pair = MergePair(); var material = ResourceMaterial(pair.First); pair.Second.sharedMaterial = material;
            var clip = Clip();
            if (animated) AnimationUtility.SetEditorCurve(clip, UniformBinding("Second", "_Gate"), AnimationCurve.Linear(0, 0, 1, 1));
            RemoveResources(SharedShaderControllers(clip));
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional") != null, Is.EqualTo(animated));
            Assert.That(pair.First.sharedMaterial, Is.SameAs(pair.Second.sharedMaterial));
            Assert.That(material.GetTexture("_ALTOConditional"), Is.Not.Null);
        }

        [Test]
        public void MaterialResourcesRecheckAfterFoldingAConstantGate()
        {
            RequireD3DAnalysis(); ShaderMeshInputs.CacheCompleteCoverage = true;
            var pair = MergePair(); var source = ResourceMaterial(pair.First); pair.Second.sharedMaterial = source;
            var clip = Clip();
            AnimationUtility.SetEditorCurve(clip, UniformBinding("Second", "_Gate"), AnimationCurve.Constant(0, 1, 0));
            var entries = SharedShaderControllers(clip);
            RemoveResources(entries);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional"), Is.Not.Null);
            var report = new AnimatorOptimizationReport();
            MaterialConstants.Optimize(root, entries, null, m => Track(m), report);
            Assert.That(report.MaterialCurves, Is.Positive);
            Assert.That(RemoveResources(entries), Is.Positive);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional"), Is.Null);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOLoad"), Is.Not.Null);
            Assert.That(source.GetTexture("_ALTOConditional"), Is.Not.Null);
            Assert.That(RemoveResources(entries), Is.Zero);
        }

        [Test]
        public void MaterialResourcesRecheckAfterAnAnimatedConsumerIsRemoved()
        {
            RequireD3DAnalysis(); ShaderMeshInputs.CacheCompleteCoverage = true;
            var pair = MergePair(); var source = ResourceMaterial(pair.First); pair.Second.sharedMaterial = source;
            var clip = Clip();
            AnimationUtility.SetEditorCurve(clip, UniformBinding("Second", "_Gate"), AnimationCurve.Linear(0, 0, 1, 1));
            var entries = SharedShaderControllers(clip);
            RemoveResources(entries);
            Assert.That(RemoveResources(entries), Is.Zero);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional"), Is.Not.Null);
            pair.Second.sharedMaterials = Array.Empty<Material>();
            Assert.That(RemoveResources(entries), Is.Positive);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional"), Is.Null);
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOLoad"), Is.Not.Null);
            Assert.That(source.GetTexture("_ALTOConditional"), Is.Not.Null);
        }

        [Test]
        public void MaterialResourcesClearOnlyReferencesAndAreIdempotent()
        {
            RequireD3DAnalysis(); Mesh("Timing"); var original = ResourceMaterial(renderer);
            original.SetTextureScale("_ALTOTransform", new Vector2(2, 3)); original.SetTextureOffset("_ALTOTransform", new Vector2(.2f, .3f));
            string before = EditorJsonUtility.ToJson(original); var entries = SharedShaderControllers();
            var messages = new List<string>(); Assert.That(RemoveResources(entries, messages: messages), Is.GreaterThanOrEqualTo(2), string.Join("\n", messages));
            var output = renderer.sharedMaterial;
            Assert.That(output, Is.Not.SameAs(original)); Assert.That(output.shader, Is.SameAs(original.shader));
            Assert.That(output.GetTexture("_ALTODead"), Is.Null); Assert.That(output.GetTexture("_ALTOTransform"), Is.Null);
            Assert.That(output.GetTextureScale("_ALTOTransform"), Is.EqualTo(new Vector2(2, 3)));
            Assert.That(output.GetTextureOffset("_ALTOTransform"), Is.EqualTo(new Vector2(.2f, .3f)));
            Assert.That(output.GetTexture("_ALTOLoad"), Is.SameAs(original.GetTexture("_ALTOLoad")));
            Assert.That(EditorJsonUtility.ToJson(original), Is.EqualTo(before));
            Assert.That(RemoveResources(entries), Is.Zero);
        }

        [TestCase("Preserved")] [TestCase("Scope")] [TestCase("Variant")]
        [TestCase("PropertyBlock")] [TestCase("ExternalReader")]
        public void MaterialResourcesPreserveProtectedAndExternalOwners(string protection)
        {
            Mesh("Timing"); var original = ResourceMaterial(renderer);
            if (protection == "Variant") original.parent = Track(new Material(original));
            if (protection == "PropertyBlock") { var block = new MaterialPropertyBlock(); block.SetFloat("_Gate", 1); renderer.SetPropertyBlock(block); }
            if (protection == "ExternalReader") PolicyChild("Reader").AddComponent<DependencyAuthoringFixture>().Material = original;
            Assert.That(RemoveResources(SharedShaderControllers(), _ => protection != "Scope", _ => protection == "Preserved"), Is.Zero);
            Assert.That(renderer.sharedMaterial, Is.SameAs(original));
        }

        [Test]
        public void MaterialResourcesRetainExternalTextureProducers()
        {
            Mesh("Timing"); var material = ResourceMaterial(renderer);
            var texture = Track(new CustomRenderTexture(4, 4)); material.SetTexture("_ALTODead", texture);
            var reason = UnusedMaterialResources.RetentionReason(material, new("_ALTODead", texture), new[] { renderer },
                FrameIndex(), new ShaderPropertyUsage(), new VrcFallbackPropertyContract(), BuildTarget.StandaloneWindows64, null);
            Assert.That(reason, Does.Contain("lifetime"));
        }

        [TestCase("Scope")] [TestCase("TextureProducer")]
        public void MaterialResourcesRetainMaterialsSharedWithUnrewritableOwners(string owner)
        {
            RequireD3DAnalysis(); var pair = MergePair(); var original = ResourceMaterial(pair.First);
            if (owner == "Scope") pair.Second.sharedMaterial = original;
            if (owner == "TextureProducer")
            {
                var other = ResourceMaterial(pair.Second);
                var producer = Track(new CustomRenderTexture(4, 4) { material = original });
                other.SetTexture("_ALTODead", producer);
            }
            RemoveResources(SharedShaderControllers(), r => owner != "Scope" || r != pair.Second);
            Assert.That(pair.First.sharedMaterial, Is.SameAs(original));
            Assert.That(original.GetTexture("_ALTODead"), Is.Not.Null);
        }

        [Test]
        public void MaterialResourcesLeaveVariantInheritanceIntactWhenCloningItsParentForAnotherRenderer()
        {
            RequireD3DAnalysis(); var pair = MergePair(); var original = ResourceMaterial(pair.First);
            var variant = Track(new Material(original)); variant.parent = original; variant.SetFloat("_Gate", 1);
            pair.Second.sharedMaterial = variant;
            var inherited = variant.GetTexture("_ALTOConditional");
            Assert.That(inherited, Is.Not.Null);
            RemoveResources(SharedShaderControllers());
            // The independently used parent can be optimized through a copy:
            // this must neither rewrite the variant nor mutate its original parent.
            Assert.That(pair.First.sharedMaterial.GetTexture("_ALTOConditional"), Is.Null);
            Assert.That(pair.Second.sharedMaterial, Is.SameAs(variant));
            Assert.That(variant.parent, Is.SameAs(original));
            Assert.That(variant.GetTexture("_ALTOConditional"), Is.SameAs(inherited));
            Assert.That(original.GetTexture("_ALTOConditional"), Is.SameAs(inherited));
        }

        [TestCase(false)] [TestCase(true)]
        public void MaterialResourcesKeepAnimatedTexturesAndDerivedInputs(bool derived)
        {
            RequireD3DAnalysis(); Mesh("Timing"); var original = ResourceMaterial(renderer);
            var clip = Clip();
            if (derived)
                AnimationUtility.SetEditorCurve(clip, UniformBinding("", "_ALTODead_TexelSize.x"), AnimationCurve.Constant(0, 1, 2));
            else
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SkinnedMeshRenderer), "material._ALTODead"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = original.GetTexture("_ALTODead") },
                        new ObjectReferenceKeyframe { time = 1, value = Track(new Texture2D(8, 8)) } });
            RemoveResources(SharedShaderControllers(clip));
            Assert.That(renderer.sharedMaterial.GetTexture("_ALTODead"), Is.SameAs(original.GetTexture("_ALTODead")));
        }

        [Test]
        public void MaterialResourcesUseImportedCoverageForInactiveMissingIncludes()
        {
            RequireD3DAnalysis(); Mesh("Timing"); var material = ResourceMaterial(renderer);
            var sources = new ShaderPropertyUsage();
            Assert.That(sources.Get(material.shader).Uncertain, Does.Contain("include"));
            var reason = UnusedMaterialResources.RetentionReason(material,
                UnusedMaterialResources.Textures(material).Single(t => t.Property == "_ALTODead"), new[] { renderer }, FrameIndex(), sources,
                new VrcFallbackPropertyContract(), BuildTarget.StandaloneWindows64, null);
            Assert.That(reason, Is.Null);
        }

        [Test]
        public void MaterialResourcesReusePossibleReadsWithoutReusingChangedConstantAssumptions()
        {
            RequireD3DAnalysis(); ShaderMeshInputs.CacheCompleteCoverage = true;
            var pair = MergePair(); var material = ResourceMaterial(pair.First); material.SetFloat("_Gate", 1);
            var query = ShaderInputQuery.Uniforms(new[] { "_ALTOConditional", "sampler_ALTOConditional" });
            var first = new ShaderPropertyUsage();
            Assert.That(first.MeshInputs.Issue(material, pair.First, FrameIndex(), query, BuildTarget.StandaloneWindows64), Is.Not.Null);
            var next = new ShaderPropertyUsage();
            Assert.That(next.MeshInputs.Issue(material, pair.First, FrameIndex(), query, BuildTarget.StandaloneWindows64), Is.Not.Null);
            Assert.That(next.MeshInputs.RetainedInputCacheHits, Is.EqualTo(1));
            Assert.That(next.MeshInputs.PreprocessCalls, Is.Zero);
            material.SetFloat("_Gate", 0);
            Assert.That(next.MeshInputs.Issue(material, pair.First, FrameIndex(), query, BuildTarget.StandaloneWindows64), Is.Null);
            var clip = Clip(); AnimationUtility.SetEditorCurve(clip, UniformBinding("First", "_Gate"), AnimationCurve.Linear(0, 0, 1, 1));
            Assert.That(next.MeshInputs.Issue(material, pair.First, FrameIndex(clip), query, BuildTarget.StandaloneWindows64), Is.Not.Null);
        }

        [Test]
        public void MaterialResourcesRetainUnknownPropertyNamesWithoutFailingTheBuild()
        {
            Mesh("Timing"); var material = ResourceMaterial(renderer);
            var reason = UnusedMaterialResources.RetentionReason(material, new("not a shader identifier", material.GetTexture("_ALTODead")),
                new[] { renderer }, FrameIndex(), new ShaderPropertyUsage(), new VrcFallbackPropertyContract(), BuildTarget.StandaloneWindows64, null);
            Assert.That(reason, Does.Contain("property name"));
        }

        [Test]
        public void MaterialResourcesRemapMaterialSwapKeysWithoutChangingSourceClips()
        {
            RequireD3DAnalysis(); var pair = MergePair(); var a = ResourceMaterial(pair.First); var b = Track(new Material(a));
            b.SetFloat("_Gate", 1); var clip = Clip();
            var binding = EditorCurveBinding.PPtrCurve("First", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[] {
                new ObjectReferenceKeyframe { time = 0, value = a }, new ObjectReferenceKeyframe { time = 1, value = b } });
            var entries = SharedShaderControllers(clip); Assert.That(RemoveResources(entries), Is.GreaterThan(0));
            var keys = entries.Values.SelectMany(c => c.AllReachableNodes()).OfType<VirtualClip>().SelectMany(c =>
                c.GetObjectCurveBindings().SelectMany(bindingValue => c.GetObjectCurve(bindingValue))).ToArray();
            Assert.That(keys.Any(k => k.value == a || k.value == b), Is.False);
            foreach (var material in keys.Select(k => k.value).OfType<Material>()) Assert.That(material.GetTexture("_ALTODead"), Is.Null);
            Assert.That(AnimationUtility.GetObjectReferenceCurve(clip, binding).Select(k => k.value), Is.EqualTo(new[] { a, b }));
        }

        [TestCase(false)] [TestCase(true)]
        public void MaterialResourcesFinalPassIsIndependentOfShaderReplacement(bool enabled)
        {
            RequireD3DAnalysis(); Mesh("Timing"); var material = ResourceMaterial(renderer);
            MaterialDescriptor();
            var settings = root.AddComponent<ALTOTraceAndOptimizeMaterials>(); settings.RemoveUnusedMaterialResources = enabled;
            settings.BakeConstantShaderInputs = false;
            var context = BuildContextForTarget(SharedShaderTarget);
            MaterialOptimizationPass.Capture(context); MaterialOptimizationPass.Prepare(context);
            var entries = SharedShaderControllers();
            int count = MaterialOptimizationPass.SpecializeFinal(context, entries, new ResolvedParameterPolicy(), null, asset => Track(asset));
            Assert.That(count > 0, Is.EqualTo(enabled));
            Assert.That(renderer.sharedMaterial.GetTexture("_ALTODead") == null, Is.EqualTo(enabled));
            Assert.That(material.GetTexture("_ALTODead"), Is.Not.Null);
        }
    }
}
