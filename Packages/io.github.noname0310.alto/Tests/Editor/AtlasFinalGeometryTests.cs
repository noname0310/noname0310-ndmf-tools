using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.MaterialAtlas;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.MeshReduction;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        private sealed class RecordingLayout : MaterialOutputProcessor
        {
            internal MaterialAtlasGroup Group;
            internal bool Late, Early, TakeOver;
            internal readonly List<MaterialAtlasSurface> Inputs = new();
            public override MaterialAtlasGroup CreateDefaultAtlas(BuildTarget target) => Group;
            public override AtlasMaterialConversionTiming DefaultAtlasMaterialConversion => Early
                ? AtlasMaterialConversionTiming.BeforeGenerators : base.DefaultAtlasMaterialConversion;
            public override bool ReplaceCoveredAtlases => TakeOver;
            public override bool LayoutAfterMeshReduction => Late;

            public override IReadOnlyList<MaterialAtlasPage> LayoutDefaultAtlas(IReadOnlyList<MaterialAtlasSurface> surfaces)
            {
                Inputs.AddRange(surfaces);
                return null;
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, true)]
        public void AtlasFinalGeometryUsesTheSelectedTriangleSetOnce(bool late, bool early, bool takeOver)
        {
            MaterialDescriptor();
            var original = renderer.sharedMesh = ReductionQuad();
            original.uv = new[] { Vector2.zero, Vector2.right, Vector2.up, new Vector2(8,4) };
            renderer.sharedMaterial = Track(new Material(Shader.Find("Unlit/Texture")));
            var settings = root.AddComponent<ALTOMeshReduction>();
            settings.ApplyOnPlatforms = OptimizationPlatforms.All;
            settings.PreserveRenderers.Clear();
            settings.TriangleBudget = 1;
            var context = new BuildContext(root,null);
            using var registry = new ObjectRegistryScope(context.ObjectRegistry);
            var simplify = MeshReductionBackend.Simplify;
            var check = MeshReductionBackend.Validate;
            var capture = MaterialAtlasBackend.Capture;
            var prepare = MaterialAtlasBackend.Prepare;
            var execute = MaterialAtlasBackend.Execute;
            var finish = MaterialAtlasBackend.Finish;
            var validate = MaterialAtlasBackend.ValidateRenderer;
            var layout = new RecordingLayout { Group = AtlasGroup(), Late = late, Early = early, TakeOver = takeOver };
            var input = renderer.sharedMaterial;
            int settled = 0;
            try
            {
                MaterialAtlasBackend.ValidateRenderer = (_, _) => null;
                MaterialAtlasBackend.Prepare = MaterialAtlasBackend.Capture = (_, _) => { };
                MaterialAtlasBackend.Execute = MaterialAtlasBackend.Finish = (_, _) => { };
                MeshReductionBackend.Validate = (_, _) => null;
                MeshReductionBackend.Simplify = (requests, _) =>
                {
                    foreach (var request in requests)
                    {
                        request.Result = Object.Instantiate(request.Source);
                        request.Result.triangles = request.Source.triangles.Take(request.Target * 3).ToArray();
                    }
                };
                Assert.That(MaterialOutputProcessor.Register(context,settings,layout),Is.True);
                var atlas = context.GetState<MaterialAtlasState>();
                Assert.That(atlas.Recipe.ExistingAtlases, Is.EqualTo(takeOver
                    ? ExistingAtlasPolicy.ReplaceFullyCovered : ExistingAtlasPolicy.Preserve));
                Assert.That(renderer.sharedMaterial != input, Is.EqualTo(early));
                if (early)
                {
                    TrackEarlyAtlasAssets();
                    Assert.That(atlas.Original(renderer.sharedMaterial), Is.SameAs(input));
                }
                MaterialAtlasPass.CaptureInputs(context);
                MaterialAtlasPass.CaptureMappedInputs(context);
                MeshReductionPass.Capture(context);
                MeshReductionPass.Prepare(context);
                MeshReductionPass.Apply(context);
                Assert.That(layout.Inputs,Is.Empty);
                for (int i = 0; i < 2; i++)
                    MaterialAtlasPass.FinishGeometry(context,new Dictionary<object, VirtualAnimatorController>(),
                        null, asset => Track(asset), () => settled++);
                Assert.That(settled,Is.EqualTo(2));
                Assert.That(renderer.sharedMesh.triangles.Length,Is.EqualTo(3));
                var surface = layout.Inputs.Single();
                Assert.That(surface.Mesh,Is.SameAs(late ? renderer.sharedMesh : original));
                Assert.That(surface.UvDomain.size,Is.EqualTo(late ? Vector2.one : new Vector2(8,4)));
            }
            finally
            {
                MeshReductionBackend.Simplify = simplify;
                MeshReductionBackend.Validate = check;
                MaterialAtlasBackend.Capture = capture;
                MaterialAtlasBackend.Prepare = prepare;
                MaterialAtlasBackend.Execute = execute;
                MaterialAtlasBackend.Finish = finish;
                MaterialAtlasBackend.ValidateRenderer = validate;
            }
        }

        private sealed class AuthoredAtlasLayout : MaterialOutputProcessor
        {
            internal readonly List<MaterialAtlasLayoutRequest> Calls = new();
            internal bool Invalid;
            internal int PageLimit = 1;
            public override int MaximumAtlasPages => PageLimit;
            public override bool SupportsAuthoredAtlas(MaterialAtlasGroup group) => group.TextureMappings.Count == 1;
            public override IReadOnlyList<MaterialAtlasPage> LayoutAtlas(MaterialAtlasLayoutRequest request)
            {
                Calls.Add(request);
                var page = request.Group;
                var materials = request.Surfaces.Select(s => s.Material).Distinct().ToDictionary(m => m, m => 1f);
                var raster = new AtlasTestRaster { Identity = true, Invalid = Invalid && Calls.Count == 2 };
                // The extension owns a snapshot, never the authoring component.
                page.Name = "changed by extension";
                return new[] { new MaterialAtlasPage(page.AtlasSize, page.PaddingPixels, materials, raster) };
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AtlasFinalGeometryDelegatedGroupsShareOneBudgetAndFallBackAtomically(bool invalid)
        {
            MaterialDescriptor();
            var source = renderer.sharedMesh = ReductionQuad();
            source.uv = new[] { Vector2.zero,Vector2.right,Vector2.up,Vector2.one };
            var first = Track(new Material(Shader.Find("Unlit/Texture")));
            var second = Track(new Material(first));
            var ignored = Track(new Material(first));
            source.subMeshCount = 3;
            for (int i = 0; i < 3; i++) source.SetTriangles(new[] {0,1,2}, i);
            var materials = new[] { first, ignored, second };
            renderer.sharedMaterials = materials;
            var settings = root.AddComponent<ALTOMaterialAtlas>();
            settings.MergeGroups = new List<MaterialAtlasGroup> {AtlasGroup(), AtlasGroup(), AtlasGroup()};
            foreach (var group in settings.MergeGroups)
                group.MaterialSelection = AtlasMaterialSelectionMode.SelectedMaterials;
            settings.MergeGroups[0].Materials.Add(first);
            settings.MergeGroups[0].TextureMappings[0].SourceProperty = "_First";
            settings.MergeGroups[2].Materials.Add(second);
            settings.MergeGroups[2].TextureMappings[0].SourceProperty = "_Last";
            var context = new BuildContext(root,null);
            using var registry = new ObjectRegistryScope(context.ObjectRegistry);
            var owner = new AuthoredAtlasLayout { Invalid = invalid };
            int saved = 0;
            var atlas = new MaterialAtlasState
            {
                CapturedRecipe = new MaterialAtlasRecipe(settings), DelegatedOwner = owner,
                SaveAsset = asset => { saved++; Track(asset); }
            };
            var ids = new[] { 0, -1, 2 };
            atlas.Plans.Add(new AtlasRendererPlan { Renderer = renderer, Mesh = source,
                Groups = ids, Materials = materials, UvDomain = new Rect(0,0,1,1) });
            var log = new List<string>();
            Assert.That(MaterialAtlasLayout.TryApply(context, atlas, log, null), Is.EqualTo(!invalid));
            Assert.That(owner.Calls.Select(c => c.MaximumPages), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(owner.Calls.All(c => c.IsAuthored), Is.True);
            Assert.That(owner.Calls.Select(c => c.Surfaces.Single().TextureProperty), Is.EqualTo(new[] {"_First","_Last"}));
            Assert.That(log.Any(t => t.Contains("distinct material groups")), Is.True);
            Assert.That(atlas.Recipe.MergeGroups.Any(g => g.Name == "changed by extension"), Is.False);
            Assert.That(settings.MergeGroups.Count, Is.EqualTo(3));
            Assert.That(atlas.Recipe.MergeGroups.Count, Is.EqualTo(invalid ? 3 : 2));
            Assert.That(atlas.Plans.Single().Groups, Is.EqualTo(invalid ? ids : new[] {0,-1,1}));
            Assert.That(renderer.sharedMaterials[1], Is.SameAs(ignored));
            if (invalid)
            {
                Assert.That(atlas.Rasters, Is.Null);
                Assert.That(saved, Is.Zero);
                Assert.That(renderer.sharedMaterials, Is.EqualTo(materials));
            }
            else
            {
                Assert.That(renderer.sharedMaterials[0], Is.Not.SameAs(first));
                Assert.That(renderer.sharedMaterials[2], Is.Not.SameAs(second));
                Assert.That(renderer.sharedMaterials[0], Is.Not.SameAs(renderer.sharedMaterials[2]));
            }
        }

        private sealed class AtlasTestRaster : MaterialAtlasRaster
        {
            internal bool Identity, Invalid, Tiled;
            internal Texture2D Created;
            public override bool AllowsTiledUVs => Tiled;
            public override Vector2 Map(Renderer r, int slot, int index, Vector2 uv)
                => Invalid ? new Vector2(float.NaN,1) : Identity ? uv : uv*.5f;
            public override Texture2D CreateImage(BuildTarget target)
            {
                Created = new Texture2D(16,16,TextureFormat.RGBA32,true,false);
                Created.Apply();
                TextureMipChain.EnableStreaming(Created,0);
                return Created;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AtlasFinalGeometryRejectsInvalidCoordinatesBeforeReservingAnyUVs(bool allowTiling)
        {
            MaterialDescriptor();
            var mesh = renderer.sharedMesh = ReductionQuad();
            mesh.uv = new[] { Vector2.zero,Vector2.right,Vector2.up,Vector2.one };
            var first = renderer.sharedMaterial = Track(new Material(Shader.Find("Unlit/Texture")));
            var other = new GameObject("Other").AddComponent<SkinnedMeshRenderer>();
            other.transform.SetParent(root.transform,false);
            other.sharedMesh = mesh;
            var second = other.sharedMaterial = Track(new Material(first));
            var settings = root.AddComponent<ALTOMaterialAtlas>();
            settings.MergeGroups = new List<MaterialAtlasGroup> {AtlasGroup(),AtlasGroup()};
            var context = new BuildContext(root,null);
            using var registry = new ObjectRegistryScope(context.ObjectRegistry);
            var firstPage = new AtlasTestRaster();
            var secondPage = new AtlasTestRaster { Invalid=true, Tiled=allowTiling };
            int saved = 0, evacuated = 0;
            var state = new MaterialAtlasState
            {
                CapturedRecipe = new MaterialAtlasRecipe(settings),
                DefaultOwner = new RecordingLayout(),
                Rasters = new MaterialAtlasRaster[] {firstPage,secondPage},
                SaveAsset = asset => { saved++; Track(asset); }
            };
            state.Plans.Add(new AtlasRendererPlan { Renderer=renderer,Mesh=mesh,Groups=new[] {0},Materials=new[] {first} });
            state.Plans.Add(new AtlasRendererPlan { Renderer=other,Mesh=mesh,Groups=new[] {1},Materials=new[] {second} });
            var previous = MaterialAtlasBackend.PreserveOriginalUv;
            try
            {
                MaterialAtlasBackend.PreserveOriginalUv = (_,_) => evacuated++;
                var messages = new List<string>();
                Assert.That(AtlasRasterExecution.TryApply(context,state,messages),Is.False);
                Assert.That(messages.Single(),Does.Contain("Invalid atlas coordinate"));
                Assert.That(firstPage.Created == null && secondPage.Created == null,Is.True);
                Assert.That(saved,Is.Zero);
                Assert.That(evacuated,Is.Zero);
                Assert.That(renderer.sharedMesh,Is.SameAs(mesh));
                Assert.That(renderer.sharedMaterial,Is.SameAs(first));
                Assert.That(other.sharedMaterial,Is.SameAs(second));

                secondPage.Invalid = false;
                secondPage.Identity = true;
                Assert.That(AtlasRasterExecution.TryApply(context,state,messages),Is.True);
                Assert.That(evacuated,Is.EqualTo(1));
                Assert.That(renderer.sharedMesh,Is.Not.SameAs(mesh));
                Assert.That(other.sharedMesh,Is.SameAs(mesh));
                Assert.That(other.sharedMaterial.mainTexture,Is.EqualTo(secondPage.Created));
            }
            finally { MaterialAtlasBackend.PreserveOriginalUv = previous; }
        }

        [Test]
        public void AtlasFinalGeometryIgnoresRetainedDeadVerticesAndHandlesBaseVertex()
        {
            var original = ReductionQuad();
            original.uv = new[] { new Vector2(108,112), Vector2.zero, Vector2.right, Vector2.up };
            original.SetIndices(new[] { 0,1,2 },MeshTopology.Triangles,0,false,1);
            Assert.That(MaterialAtlasPass.ValidateMesh(original,new[] {0},out _),Does.Contain("64 tiles"));
            Assert.That(MaterialAtlasPass.ValidateMesh(original,new[] {0},out var domain,true),Is.Null);
            Assert.That(domain.size,Is.EqualTo(Vector2.one));
            var result = Track(AtlasMeshRemap.Apply(original,(_, _, uv) => uv * .5f));
            Assert.That(result.GetBaseVertex(0),Is.EqualTo(1));
            Assert.That(result.uv[0],Is.EqualTo(original.uv[0]));
            Assert.That(result.uv[2],Is.EqualTo(new Vector2(.5f,0)));
            Assert.That(original.uv[2],Is.EqualTo(Vector2.right));
            original.SetTriangles(Array.Empty<int>(),0);
            Assert.That(MaterialAtlasPass.ValidateMesh(original,new[] {0},out _,true),Does.Contain("no triangles"));
        }
    }
}
