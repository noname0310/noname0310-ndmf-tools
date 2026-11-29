using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.platform;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Meshes;
using NUnit.Framework;
using Unity.Collections;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.MeshReduction.Tests
{
    public sealed class MeshiaReductionTests
    {
        private Scene scene;
        private GameObject root;
        private readonly List<Object> assets = new();
        private T Track<T>(T item) where T : Object { assets.Add(item); return item; }

        [SetUp]
        public void SetUp()
        {
            scene = EditorSceneManager.NewPreviewScene(); root = Track(new GameObject("Reduction test"));
            SceneManager.MoveGameObjectToScene(root, scene); root.AddComponent<VRCAvatarDescriptor>();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var asset in assets.AsEnumerable().Reverse()) if (asset != null) Object.DestroyImmediate(asset);
            assets.Clear(); EditorSceneManager.ClosePreviewScene(scene);
        }

        private SkinnedMeshRenderer Grid(string name, bool morph = false, int n = 20)
        {
            var child = new GameObject(name); child.transform.SetParent(root.transform, false);
            var renderer = child.AddComponent<SkinnedMeshRenderer>();
            var mesh = Track(new Mesh { name = name });
            var vertices = new Vector3[(n + 1) * (n + 1)]; var weights = new BoneWeight[vertices.Length];
            for (int y = 0; y <= n; y++) for (int x = 0; x <= n; x++)
            {
                int i = y * (n + 1) + x; vertices[i] = new Vector3(x / (float)n, y / (float)n, 0);
                weights[i] = new BoneWeight { boneIndex0 = 0, weight0 = 1 - vertices[i].x, boneIndex1 = 1, weight1 = vertices[i].x };
            }
            var triangles = new List<int>();
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
            { int i = y * (n + 1) + x; triangles.AddRange(new[] { i, i + 1, i + n + 1, i + 1, i + n + 2, i + n + 1 }); }
            mesh.vertices = vertices; mesh.uv = vertices.Select(v => new Vector2(v.x, v.y)).ToArray();
            mesh.triangles = triangles.ToArray(); mesh.boneWeights = weights; mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            if (morph)
            {
                var deltas = vertices.Select(v => new Vector3(0, 0, 0.1f + v.x * 0.1f)).ToArray();
                mesh.AddBlendShapeFrame("Morph", 50, deltas.Select(v => v * 0.5f).ToArray(), null, null);
                mesh.AddBlendShapeFrame("Morph", 100, deltas, null, null);
            }
            var boneA = new GameObject(name + " bone A"); boneA.transform.SetParent(root.transform, false);
            var boneB = new GameObject(name + " bone B"); boneB.transform.SetParent(root.transform, false);
            renderer.sharedMesh = mesh; renderer.bones = new[] { boneA.transform, boneB.transform }; renderer.rootBone = root.transform;
            renderer.sharedMaterial = Track(new Material(Shader.Find("Unlit/Texture")));
            return renderer;
        }

        private ReductionRequest Request(SkinnedMeshRenderer renderer, int target = 200, int minimum = 1) => new()
        {
            Renderer = renderer, Source = renderer.sharedMesh, Count = (int)MeshReductionPass.Triangles(renderer.sharedMesh),
            Target = target, Minimum = minimum, Floor = minimum, Weight = 1,
            Report = new MeshReductionEntryReport { Before = MeshReductionPass.Triangles(renderer.sharedMesh), After = MeshReductionPass.Triangles(renderer.sharedMesh) }
        };

        [TestCase(false)] [TestCase(true)]
        public void ImpossibleFixedGeometryOrMinimaLeaveUnrelatedMeshesUnchanged(bool minima)
        {
            var first = Grid("Hair"); var second = Grid("Body");
            var requests = new List<ReductionRequest> { Request(first, minimum: minima ? 600 : 1), Request(second, minimum: minima ? 600 : 1) };
            long fixedTriangles = minima ? 0 : 1600;
            var report = new MeshReductionReport { Budget = 1000, InputTriangles = 1600 + fixedTriangles, FixedTriangles = fixedTriangles };
            MeshReductionPass.Reduce(requests, report, false);
            Assert.That(report.SkippedForImpossibleMinimum, Is.True);
            Assert.That(report.MinimumRequiredTriangles, Is.EqualTo(minima ? 1200 : 1602));
            Assert.That(report.Iterations, Is.Zero);
            Assert.That(report.OutputTriangles, Is.EqualTo(report.InputTriangles));
            foreach (var request in requests)
            {
                Track(request.Result);
                Assert.That(request.Result, Is.Null, "Impossible budgets must not generate nearly empty replacements.");
                Assert.That(request.Report.After, Is.EqualTo(800));
                Assert.That(MeshReductionPass.Triangles(request.Source), Is.EqualTo(800));
            }
        }

        [Test]
        public void ReductionPrepareCapturesTemporaryBoundariesWithoutChangingLiveness()
        {
            var face = Grid("Face"); var top = Grid("Top");
            var hair = Grid("Hair"); Grid("Body"); Grid("Other clothes");
            top.enabled = false;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.PreserveRenderers.Add(face); settings.PreserveRenderers.Add(top);
            var context = new BuildContext(root, null);
            using (new ObjectRegistryScope(context.ObjectRegistry))
            { MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context); }
            Assert.That(settings.BuildMergeBoundaries, Is.EquivalentTo(new[] { face, top }));
            Assert.That(settings.BuildInputRenderers, Has.Length.EqualTo(5));
            Assert.That(settings.BuildMergeBoundaries, Has.No.Member(hair));
            Assert.That(top.enabled, Is.False);
        }

        [TestCase(false)] [TestCase(true)]
        public void ExternalAutomaticMergePreservesOnlySelectedGeometryAndStillCollectsDisabledInputs(bool disabledSelection)
        {
            var traceType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Anatawa12.AvatarOptimizer.TraceAndOptimize")).FirstOrDefault(t => t != null);
            if (traceType == null) Assert.Ignore("The optional Avatar Optimizer integration is not installed.");
            root.AddComponent<Animator>(); root.AddComponent(traceType);
            var top = Grid("Top"); var first = Grid("Hair"); Grid("Body"); Grid("Other clothes");
            // Every source uses an equivalent material so the control group can auto-merge.
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>())
            { renderer.sharedMaterial = first.sharedMaterial; renderer.probeAnchor = root.transform; }
            SkinnedMeshRenderer disabled = null;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.PreserveRenderers.Add(top); settings.TriangleBudget = 1400;
            settings.PreserveBorderEdges = false; settings.OnBudgetUnreachable = BudgetExceededAction.Error;
            if (disabledSelection)
            {
                disabled = Grid("Disabled preserved selection"); disabled.enabled = false;
                settings.PreserveRenderers.Add(disabled);
            }
            string output = "Assets/__ALTO_ReductionMerge_Test_" + Guid.NewGuid().ToString("N");
            try
            {
                using var outputScope = new OverrideTemporaryDirectoryScope(output);
                var context = AvatarProcessor.ProcessAvatar(root, PlatformRegistry.PlatformProviders["nadena.dev.ndmf.vrchat.avatar3"]);
                Assert.That(context.Successful, Is.True, string.Join("\n", context.ErrorReport.Errors.Select(e => e.TheError)));
                var report = context.GetState<OptimizationBuildReport>().MeshReduction;
                Assert.That(report, Is.Not.Null);
                Assert.That(report.FixedTriangles, Is.EqualTo(800));
                Assert.That(report.BudgetReached, Is.True);
                Assert.That(report.OutputTriangles, Is.LessThanOrEqualTo(1400));
                Assert.That(report.Renderers.Single(r => r.Sources.Contains("Top")).After, Is.EqualTo(800));
                // AAO separately pins Root/Body for MMD compatibility. The other
                // matching-policy renderers must remain eligible for auto-merging.
                Assert.That(report.Renderers.Any(r => r.Sources.Contains("Hair") && r.Sources.Contains("Other clothes")), Is.True,
                    "The matching-policy control group must still exercise foreign automatic merging: " +
                    string.Join("; ", report.Renderers.Select(r => r.Renderer + " [" + string.Join(", ", r.Sources) + "]")));
                if (disabledSelection) Assert.That(disabled == null, Is.True, "Preservation is a quality policy, not a runtime dependency.");
            }
            finally
            {
                if (UnityEditor.AssetDatabase.IsValidFolder(output)) UnityEditor.AssetDatabase.DeleteAsset(output);
            }
        }

        [Test]
        public void ReductionPreservesSkinningMorphFramesUvsAndBorderPositions()
        {
            var renderer = Grid("Skin", true); var source = renderer.sharedMesh;
            var originalVertices = source.vertices; var request = Request(renderer);
            MeshiaReductionBackend.Simplify(new[] { request }, true); Track(request.Result);
            MeshReductionPass.ValidateResult(request);
            var output = request.Result;
            Assert.That(MeshReductionPass.Triangles(output), Is.EqualTo(200));
            Assert.That(output.vertexCount, Is.LessThan(source.vertexCount));
            Assert.That(output.uv.Length, Is.EqualTo(output.vertexCount));
            var delta = new Vector3[output.vertexCount]; output.GetBlendShapeFrameVertices(0, 1, delta, null, null);
            var outputVertices = output.vertices;
            for (int i = 0; i < outputVertices.Length; i++)
            {
                Assert.That((delta[i] - new Vector3(0, 0, 0.1f + outputVertices[i].x * 0.1f)).magnitude, Is.LessThan(1e-5));
                Assert.That((output.uv[i] - new Vector2(outputVertices[i].x, outputVertices[i].y)).magnitude, Is.LessThan(1e-5));
            }
            foreach (var border in originalVertices.Where(v => v.x == 0 || v.x == 1 || v.y == 0 || v.y == 1))
                Assert.That(outputVertices.Any(v => (v - border).sqrMagnitude < 1e-10), Is.True, "Border vertex " + border);
            renderer.sharedMesh = output; renderer.SetBlendShapeWeight(0, 100); renderer.bones[1].localPosition = Vector3.up * 0.2f;
            var baked = Track(new Mesh()); renderer.BakeMesh(baked);
            for (int i = 0; i < outputVertices.Length; i++)
            {
                var expected = outputVertices[i] + new Vector3(0, 0.2f * outputVertices[i].x, 0.1f + outputVertices[i].x * 0.1f);
                Assert.That((baked.vertices[i] - expected).magnitude, Is.LessThan(2e-5));
            }
            Assert.That(source.vertices, Is.EqualTo(originalVertices)); Assert.That(source.triangles.Length / 3, Is.EqualTo(800));
        }

        [Test]
        public void BatchReductionRetainsSubmeshLayoutAndSourceBuffers()
        {
            var first = Grid("First"); var second = Grid("Second");
            var source = first.sharedMesh; var triangles = source.triangles;
            source.subMeshCount = 2; source.SetTriangles(triangles.Take(1200).ToArray(), 0); source.SetTriangles(triangles.Skip(1200).ToArray(), 1);
            var requests = new[] { Request(first), Request(second) };
            MeshiaReductionBackend.Simplify(requests, true);
            foreach (var request in requests) { Track(request.Result); MeshReductionPass.ValidateResult(request); }
            Assert.That(requests[0].Result.subMeshCount, Is.EqualTo(2));
            Assert.That(requests.All(r => MeshReductionPass.Triangles(r.Result) <= 200), Is.True);
            Assert.That(source.triangles, Is.EqualTo(triangles));
        }

        [TestCase(false, false)] [TestCase(false, true)]
        [TestCase(true, false)] [TestCase(true, true)]
        public void ReductionKeepsCoincidentSkinnedIslandsSeparate(bool sharedBone, bool morph)
        {
            var renderer = Grid("Overlapping bind geometry", false, 8);
            var mesh = renderer.sharedMesh;
            var vertices = mesh.vertices; var triangles = mesh.triangles; var uv = mesh.uv;
            mesh.vertices = vertices.Concat(vertices).ToArray(); mesh.uv = uv.Concat(uv).ToArray();
            mesh.triangles = triangles.Concat(triangles.Select(i => i + vertices.Length)).ToArray();
            mesh.boneWeights = Enumerable.Range(0, 2 * vertices.Length).Select(i =>
                new BoneWeight { boneIndex0 = i < vertices.Length ? 0 : 1, weight0 = 1 }).ToArray();
            if (sharedBone)
            {
                renderer.bones = new[] { root.transform, root.transform };
                mesh.bindposes = new[] { Matrix4x4.Translate(Vector3.left * 2), Matrix4x4.Translate(Vector3.right * 2) };
            }
            else
            {
                renderer.bones[0].localPosition = Vector3.left * 2;
                renderer.bones[1].localPosition = Vector3.right * 2;
            }
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            if (morph) mesh.AddBlendShapeFrame("Move", 100,
                Enumerable.Repeat(Vector3.forward * .1f, mesh.vertexCount).ToArray(), null, null);
            var originalTriangles = mesh.triangles;
            var request = Request(renderer, 100);
            MeshiaReductionBackend.Simplify(new[] { request }, false); Track(request.Result);
            MeshReductionPass.ValidateResult(request);
            renderer.sharedMesh = request.Result;
            var baked = Track(new Mesh()); renderer.BakeMesh(baked);
            var positions = baked.vertices;
            Assert.That(positions.Any(p => p.x < -1), Is.True, "The left island must survive.");
            Assert.That(positions.Any(p => p.x > 1), Is.True, "The right island must survive.");
            var reducedTriangles = baked.triangles;
            for (int i = 0; i < reducedTriangles.Length; i += 3)
            {
                bool side = positions[reducedTriangles[i]].x < 0;
                Assert.That(positions[reducedTriangles[i + 1]].x < 0, Is.EqualTo(side), "Reduction connected independently skinned islands.");
                Assert.That(positions[reducedTriangles[i + 2]].x < 0, Is.EqualTo(side), "Reduction connected independently skinned islands.");
            }
            Assert.That(request.Result.triangles.Length / 3, Is.LessThanOrEqualTo(100));
            Assert.That(mesh.vertices, Is.EqualTo(vertices.Concat(vertices).ToArray()));
            Assert.That(mesh.triangles, Is.EqualTo(originalTriangles));
        }

        [Test]
        public void ReductionBudgetsIncludeProtectedFacesWithoutChangingTheirMesh()
        {
            var face = Grid("Face", true); var clothes = Grid("Clothes"); var originalFace = face.sharedMesh;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.PreserveRenderers.Add(face); settings.TriangleBudget = 1000; settings.OnBudgetUnreachable = BudgetExceededAction.Error;
            var context = new BuildContext(root, null);
            using (new ObjectRegistryScope(context.ObjectRegistry))
            {
                MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context); MeshReductionPass.Apply(context);
                Track(clothes.sharedMesh);
            }
            var report = context.GetState<OptimizationBuildReport>().MeshReduction;
            Assert.That(report.FixedTriangles, Is.EqualTo(800)); Assert.That(report.OutputTriangles, Is.LessThanOrEqualTo(1000));
            Assert.That(face.sharedMesh, Is.SameAs(originalFace)); Assert.That(root.GetComponent<ALTOMeshReduction>(), Is.Null);
        }

        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(1, true)]
        public void ReductionReservesRepeatedPassGeometryBeforeMerging(int extraPasses, bool preserveFace)
        {
            var body = Grid("Repeated-pass body"); var face = Grid("Face");
            body.sharedMaterials = Enumerable.Repeat(body.sharedMaterial, 1 + extraPasses).ToArray();
            var originalFace = face.sharedMesh;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.TriangleBudget = preserveFace ? 1100 : 900;
            settings.OnBudgetUnreachable = BudgetExceededAction.Error;
            if (preserveFace) settings.PreserveRenderers.Add(face);
            var context = new BuildContext(root, null);
            var optimization = context.GetState<MeshOptimizationState>();
            optimization.Scope = new OptimizationBuildScope { Root = root.transform };
            optimization.MergeRenderers = true;
            using (new ObjectRegistryScope(context.ObjectRegistry))
            {
                MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context);
                MeshReductionPass.ApplyFinal(context, new Dictionary<object, VirtualAnimatorController>(), null, o => assets.Add(o));
                var report = context.GetState<OptimizationBuildReport>().MeshReduction;
                Assert.That(report.ReservedMaterialPassTriangles, Is.GreaterThan(0));
                Assert.That(report.BudgetedTriangles, Is.LessThanOrEqualTo(settings.TriangleBudget));
                if (preserveFace) Assert.That(face.sharedMesh, Is.SameAs(originalFace));
                // Put the repeated passes before another source: Unity can no longer
                // express them as surplus slots drawing only the last submesh.
                using var assembly = SkinnedMeshAssembler.Create(new[] { body, face }, false);
                Assert.That(MeshReductionPass.Triangles(assembly.Mesh), Is.EqualTo(report.BudgetedTriangles));
                body.sharedMesh = Track(assembly.Mesh); assembly.Mesh = null;
                Object.DestroyImmediate(face.gameObject);
                MeshReductionPass.ValidateFinalBudget(context);
                Assert.That(report.FinalOutputTriangles, Is.LessThanOrEqualTo(settings.TriangleBudget));
                Assert.That(report.BudgetReached, Is.True);
            }
        }

        [Test]
        public void StandaloneReductionDoesNotReserveUnexpandedMaterialPasses()
        {
            var body = Grid("Unmerged body");
            body.sharedMaterials = new[] { body.sharedMaterial, body.sharedMaterial };
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.TriangleBudget = 800;
            var context = new BuildContext(root, null);
            using (new ObjectRegistryScope(context.ObjectRegistry))
            {
                MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context);
                MeshReductionPass.ApplyFinal(context, new Dictionary<object, VirtualAnimatorController>(), null, o => assets.Add(o));
                var report = context.GetState<OptimizationBuildReport>().MeshReduction;
                Assert.That(report.ReservedMaterialPassTriangles, Is.Zero);
                Assert.That(report.OutputTriangles, Is.EqualTo(800));
            }
        }

        [Test]
        public void FinalBudgetFollowsGeometryMergedIntoADestinationOutsideItsScope()
        {
            var scoped = Grid("Scoped body"); var outside = Grid("Outside face");
            var context = new BuildContext(root, null);
            var state = context.GetState<MeshReductionState>();
            state.Scope = new OptimizationBuildScope { Root = scoped.transform };
            state.Completed = true; state.OnUnreachable = BudgetExceededAction.Error;
            context.GetState<OptimizationBuildReport>().MeshReduction = new MeshReductionReport { Budget = 900, OutputTriangles = 800 };
            using (new ObjectRegistryScope(context.ObjectRegistry))
            {
                MeshReductionPass.RecordAssembly(context, new[] { scoped, outside }, outside);
                using var assembly = SkinnedMeshAssembler.Create(new[] { outside, scoped }, false);
                outside.sharedMesh = Track(assembly.Mesh); assembly.Mesh = null;
                Object.DestroyImmediate(scoped.gameObject);
                var error = Assert.Throws<InvalidOperationException>(() => MeshReductionPass.ValidateFinalBudget(context));
                Assert.That(error.Message, Does.Contain("1600"));
                Assert.That(context.GetState<OptimizationBuildReport>().MeshReduction.FinalOutputTriangles, Is.EqualTo(1600));
            }
        }

        [Test]
        public void ReductionCountsUnselectedMeshesAndRefusesImpossibleErrorBudgets()
        {
            var selected = Grid("Selected"); var other = Grid("Unselected");
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.TargetSelection = RendererSelectionMode.SelectedRenderers;
            settings.ReductionTargets.Add(selected); settings.TriangleBudget = 10; settings.OnBudgetUnreachable = BudgetExceededAction.Error;
            var context = new BuildContext(root, null);
            MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context);
            Assert.Throws<InvalidOperationException>(() => MeshReductionPass.Apply(context)); Track(selected.sharedMesh);
            var report = context.GetState<OptimizationBuildReport>().MeshReduction;
            Assert.That(report.FixedTriangles, Is.EqualTo(800)); Assert.That(report.OutputTriangles, Is.GreaterThan(10));
            Assert.That(report.BudgetReached, Is.False); Assert.That(MeshReductionPass.Triangles(other.sharedMesh), Is.EqualTo(800));
        }

        [TestCase(RendererSelectionMode.AllRenderersInScope)]
        [TestCase(RendererSelectionMode.SelectedRenderers)]
        public void EmptyReductionSelectionHasExplicitAllOrNoneSemantics(RendererSelectionMode mode)
        {
            var first = Grid("Existing"); var original = first.sharedMesh;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.TargetSelection = mode; settings.TriangleBudget = 1000; settings.OnBudgetUnreachable = BudgetExceededAction.Error;
            var context = new BuildContext(root, null);
            MeshReductionPass.Capture(context);
            var generated = Grid("Generated"); generated.gameObject.SetActive(false); var generatedSource = generated.sharedMesh;
            MeshReductionPass.Prepare(context);
            if (mode == RendererSelectionMode.SelectedRenderers)
            {
                Assert.Throws<InvalidOperationException>(() => MeshReductionPass.Apply(context));
                Assert.That(first.sharedMesh, Is.SameAs(original)); Assert.That(generated.sharedMesh, Is.SameAs(generatedSource));
                Assert.That(context.GetState<OptimizationBuildReport>().MeshReduction.FixedTriangles, Is.EqualTo(1600));
            }
            else
            {
                MeshReductionPass.Apply(context); Track(first.sharedMesh); Track(generated.sharedMesh);
                Assert.That(context.GetState<OptimizationBuildReport>().MeshReduction.OutputTriangles, Is.LessThanOrEqualTo(1000));
                Assert.That(context.GetState<OptimizationBuildReport>().MeshReduction.Renderers.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public void RendererMinimumIsRespectedWhenMeshiaCannotHitTheExactCount()
        {
            var renderer = Grid("Minimum", true, 1); var request = Request(renderer, 1, 1);
            var report = new MeshReductionReport { Budget = 1, InputTriangles = 2 };
            MeshReductionPass.Reduce(new List<ReductionRequest> { request }, report, false);
            if (request.Result != null) Track(request.Result);
            Assert.That(report.OutputTriangles, Is.GreaterThanOrEqualTo(1));
            Assert.That(request.Result == null || MeshReductionPass.Triangles(request.Result) >= 1, Is.True);
        }

        [Test]
        public void VariableLengthSkinningIsRetainedInsteadOfSilentlyTruncated()
        {
            var renderer = Grid("Five influences", false, 1);
            // Unity 2022 cannot convert an existing legacy BoneWeight stream in-place to five influences.
            var mesh = Track(new Mesh { vertices = renderer.sharedMesh.vertices, triangles = renderer.sharedMesh.triangles });
            renderer.sharedMesh = mesh;
            mesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 5).ToArray();
            using var counts = new NativeArray<byte>(Enumerable.Repeat((byte)5, mesh.vertexCount).ToArray(), Allocator.Temp);
            using var weights = new NativeArray<BoneWeight1>(Enumerable.Range(0, mesh.vertexCount * 5).Select(i => new BoneWeight1 { boneIndex = i % 5, weight = 0.2f }).ToArray(), Allocator.Temp);
            mesh.SetBoneWeights(counts, weights);
            Assert.That(MeshiaReductionBackend.Validate(renderer, mesh), Does.Contain("four"));
        }

        [Test]
        public void InactivePolicyDoesNotRequireMeshiaOrChangeMeshes()
        {
            var renderer = Grid("Unchanged"); var source = renderer.sharedMesh;
            var settings = root.AddComponent<ALTOMeshReduction>(); settings.ApplyOnPlatforms = OptimizationPlatforms.None;
            var context = new BuildContext(root, null); MeshReductionPass.Capture(context); MeshReductionPass.Prepare(context); MeshReductionPass.Apply(context);
            Assert.That(renderer.sharedMesh, Is.SameAs(source)); Assert.That(context.GetState<OptimizationBuildReport>().MeshReduction, Is.Null);
        }
    }
}
