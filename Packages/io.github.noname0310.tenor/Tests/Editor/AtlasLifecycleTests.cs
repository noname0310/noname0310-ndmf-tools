using System;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class AtlasLifecycleTests
    {
        private GameObject root;
        private Scene scene;
        private string sourceFolder, buildFolder;

        [SetUp]
        public void CreateAvatar()
        {
            scene = EditorSceneManager.NewPreviewScene();
            root = new GameObject("Atlas test");
            SceneManager.MoveGameObjectToScene(root, scene);
            root.AddComponent<VRCAvatarDescriptor>();
            root.AddComponent<Animator>();
            sourceFolder = "Assets/TENORInputs_" + Guid.NewGuid().ToString("N");
            buildFolder = "Assets/TENORBuild_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", sourceFolder.Substring("Assets/".Length));
        }

        [TearDown]
        public void CleanUp()
        {
            if (root != null) Object.DestroyImmediate(root);
            if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            foreach (var folder in new[] { sourceFolder, buildFolder })
                if (!string.IsNullOrEmpty(folder) && AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
        }

        private MeshRenderer Surface(string name, Color color, int side = 32)
        {
            var go = new GameObject(name);
            go.transform.SetParent(root.transform, false);
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                uv = new[] { new Vector2(.1f, .1f), new Vector2(.9f, .1f), new Vector2(.1f, .9f) },
                triangles = new[] { 0, 1, 2 }
            };
            var image = new Texture2D(side, side, TextureFormat.RGBA32, true);
            var pixels = new Color32[side * side];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = side == 32 || (i % side + i / side) % 2 == 0 ? color : Color.white;
            image.SetPixels32(pixels);
            image.Apply();
            var material = new Material(Shader.Find("Unlit/Texture")) { mainTexture = image };
            AssetDatabase.CreateAsset(image, sourceFolder + "/" + name + ".asset");
            AssetDatabase.CreateAsset(mesh, sourceFolder + "/" + name + ".mesh.asset");
            AssetDatabase.CreateAsset(material, sourceFolder + "/" + name + ".mat");
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            return renderer;
        }

        [Test]
        public void ExclusionSurvivesMaterialClonesEvenWhenThePackedTextureIsUnregistered()
        {
            using var registry = new ObjectRegistryScope(new ObjectRegistry(root.transform));
            var a = Surface("first", Color.white);
            var b = Surface("second", Color.black);
            var original = a.sharedMaterial;
            var setting = root.AddComponent<TENORTextureOptimizer>();
            setting.PreserveTextures.Add((Texture2D)original.mainTexture);
            var processor = new TextureProcessor(setting, root);
            var clone = new Material(original) { mainTexture = b.sharedMaterial.mainTexture };
            try
            {
                ObjectRegistry.RegisterReplacedObject(original, clone);
                original.mainTexture = clone.mainTexture;
                Assert.That(processor.PreservedSlot(clone, "_MainTex"), Is.True);
                Assert.That(processor.PreservedSlot(original, "_MainTex"), Is.True);
                Assert.That(processor.PreservedSlot(clone, "_OtherTex"), Is.False);
                Assert.That(processor.PreservedSlot(b.sharedMaterial, "_MainTex"), Is.False);
            }
            finally { Object.DestroyImmediate(clone); }
        }

        private static void RequireMobile()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android &&
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS) Assert.Ignore("Run with an Android or iOS build target.");
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires the supported TexTransTool backend.");
        }

        [TestCase(AtlasMaterialConversionTiming.BeforeGenerators)]
        [TestCase(AtlasMaterialConversionTiming.AfterGenerators)]
        public void BaseColorAtlasIntegrationWithNoPlatformFilter(AtlasMaterialConversionTiming timing)
        {
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires the supported TexTransTool backend.");
            var red = Surface("first",Color.red);
            var blue = Surface("second",Color.blue);
            var optimizer = root.AddComponent<TENORTextureOptimizer>();
            optimizer.ScopeRoot = root.transform;
            optimizer.CreateBaseColorAtlas = true;
            optimizer.MaterialConversion = timing;
            optimizer.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            var referenceShader = optimizer.AtlasReference.shader;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            Assert.That(red.sharedMaterial,Is.SameAs(blue.sharedMaterial));
            Assert.That(red.sharedMaterial.shader,Is.SameAs(referenceShader));
            var image = (Texture2D)red.sharedMaterial.mainTexture;
            Assert.That(image.width,Is.EqualTo(128));
            Assert.That(image.streamingMipmaps,Is.True);
        }

        [Test]
        public void SinglePageBudgetRestoresTheLargestFittingAuthoredMips()
        {
            if (!SystemInfo.supportsComputeShaders ||
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires compute shaders and TexTransTool.");
            // Two 960-texel charts cannot share a 1024 page with either at
            // full resolution, even with the other at its minimum. Both fit
            // at mip one. A fractional fit would alter the sampling phase.
            var surfaces = new[] { Surface("a", Color.red, 1024), Surface("b", Color.green, 1024) };
            foreach (var item in surfaces)
                item.GetComponent<MeshFilter>().sharedMesh.uv = new[] {
                    new Vector2(1f/32,1f/32), new Vector2(31f/32,1f/32), new Vector2(1f/32,31f/32) };
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.ScopeRoot = root.transform;
            settings.Quality = TextureQuality.Compact;
            settings.MaximumAtlasPages = 1;
            settings.CreateBaseColorAtlas = true;
            settings.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);

            var page = (Texture2D)surfaces[0].sharedMaterial.mainTexture;
            Assert.That(surfaces[1].sharedMaterial.mainTexture,Is.SameAs(page));
            Assert.That(page.streamingMipmaps,Is.True);
            var extent = new Vector2(page.width,page.height);
            Assert.That(Math.Max(page.width,page.height),Is.EqualTo(1024));
            foreach (var item in surfaces)
            {
                var uv = item.GetComponent<MeshFilter>().sharedMesh.uv;
                for (int i = 1; i <= 2; i++)
                    Assert.That(Vector2.Scale(uv[i]-uv[0],extent).magnitude,Is.EqualTo(480).Within(.001f));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EqualChartsKeepMoreDetailOnTheLargerSurfaceUnderPagePressure(bool swap)
        {
            if (!SystemInfo.supportsComputeShaders ||
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires compute shaders and TexTransTool.");
            // A single 1024 page can keep a 600-pixel chart beside a
            // 300-pixel chart, in either orientation. Two full charts fail.
            var surfaces = new[] { Surface("a", Color.red, 1024), Surface("b", Color.blue, 1024) };
            int large = swap ? 1 : 0;
            surfaces[1-large].transform.localScale = Vector3.one * .1f;
            foreach (var item in surfaces)
                item.GetComponent<MeshFilter>().sharedMesh.uv = new[] {
                    Vector2.zero,Vector2.right*(600f/1024),Vector2.up*(600f/1024) };
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.ScopeRoot = root.transform;
            settings.Quality = TextureQuality.Compact;
            settings.MaximumAtlasPages = 1;
            settings.CreateBaseColorAtlas = true;
            settings.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);

            var page = (Texture2D)surfaces[0].sharedMaterial.mainTexture;
            Assert.That(surfaces[1].sharedMaterial.mainTexture,Is.SameAs(page));
            var extent = new Vector2(page.width,page.height);
            for (int i = 0; i < surfaces.Length; i++)
            {
                var uv = surfaces[i].GetComponent<MeshFilter>().sharedMesh.uv;
                float length = Vector2.Scale(uv[1]-uv[0],extent).magnitude;
                Assert.That(length,Is.EqualTo(i == large ? 600 : 300).Within(.001f));
            }
        }

        [TestCase(AtlasMaterialConversionTiming.BeforeGenerators)]
        [TestCase(AtlasMaterialConversionTiming.AfterGenerators)]
        public void AnEmptyMaterialSlotCannotReservePixelsOnTheFinalAtlas(AtlasMaterialConversionTiming timing)
        {
            if (!SystemInfo.supportsComputeShaders ||
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires compute shaders and TexTransTool.");
            var surface = Surface("visible",Color.red);
            var discarded = Surface("removed",Color.green,1024);
            var mesh = surface.GetComponent<MeshFilter>().sharedMesh;
            mesh.subMeshCount = 2;
            mesh.SetTriangles(Array.Empty<int>(),1);
            surface.sharedMaterials = new[] {surface.sharedMaterial,discarded.sharedMaterial};
            Object.DestroyImmediate(discarded.gameObject);
            var optimizer = root.AddComponent<TENORTextureOptimizer>();
            optimizer.ScopeRoot = root.transform;
            optimizer.CreateBaseColorAtlas = true;
            optimizer.MaterialConversion = timing;
            optimizer.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            var referenceShader = optimizer.AtlasReference.shader;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            var result = (Texture2D)surface.sharedMaterial.mainTexture;
            Assert.That(surface.sharedMaterial.shader,Is.SameAs(referenceShader));
            Assert.That(result.width,Is.LessThanOrEqualTo(128));
            Assert.That(result.height,Is.LessThanOrEqualTo(128));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FullSheetKeepsItsResolutionWithoutAnOuterGutter(bool tiled)
        {
            if (!SystemInfo.supportsComputeShaders ||
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires compute shaders and TexTransTool.");
            var surface = Surface("Sheet",Color.blue,1024);
            var mesh = surface.GetComponent<MeshFilter>().sharedMesh;
            mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.up };
            var original = surface.sharedMaterial.mainTexture;
            original.wrapModeU = TextureWrapMode.Repeat;
            original.wrapModeV = TextureWrapMode.Mirror;
            original.filterMode = FilterMode.Point;
            MeshRenderer other = null;
            Vector2[] transformed = null;
            if (tiled)
            {
                other = Surface("Tiled",Color.white);
                other.sharedMaterial.mainTexture = original;
                var otherMesh = other.GetComponent<MeshFilter>().sharedMesh;
                otherMesh.uv = new[] { new Vector2(-.5f,-.5f), Vector2.right, new Vector2(.25f,2) };
                var tiling = other.sharedMaterial.mainTextureScale = new Vector2(3,-2);
                var shift = other.sharedMaterial.mainTextureOffset = new Vector2(-.25f,1.25f);
                transformed = otherMesh.uv.Select(uv => Vector2.Scale(uv,tiling) + shift).ToArray();
            }
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.Quality = TextureQuality.Compact;
            settings.ScopeRoot = root.transform;
            settings.CreateBaseColorAtlas = true;
            settings.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            var result = (Texture2D)surface.sharedMaterial.mainTexture;
            Assert.That(result.width,Is.EqualTo(1024));
            Assert.That(result.height,Is.EqualTo(1024));
            Assert.That(result.mipmapCount,Is.EqualTo(11));
            Assert.That(result.streamingMipmaps,Is.True);
            Assert.That(result.wrapModeU,Is.EqualTo(TextureWrapMode.Repeat));
            Assert.That(result.wrapModeV,Is.EqualTo(TextureWrapMode.Mirror));
            Assert.That(result.filterMode,Is.EqualTo(FilterMode.Point));
            Assert.That(surface.GetComponent<MeshFilter>().sharedMesh.uv,Is.EqualTo(mesh.uv));
            if (tiled)
            {
                Assert.That(other.sharedMaterial,Is.SameAs(surface.sharedMaterial));
                Assert.That(other.GetComponent<MeshFilter>().sharedMesh.uv,Is.EqualTo(transformed));
                Assert.That(other.sharedMaterial.mainTextureScale,Is.EqualTo(Vector2.one));
                Assert.That(other.sharedMaterial.mainTextureOffset,Is.EqualTo(Vector2.zero));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SingleSourceKeepsItsUvOnlyWhenTheSourceMappingIsUnchanged(bool transformed)
        {
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires the supported TexTransTool backend.");
            var first = Surface("original", Color.red, 16);
            var second = Surface("shared", Color.blue, 16);
            var input = (Texture2D)first.sharedMaterial.mainTexture;
            using (var so = new SerializedObject(input))
            {
                so.FindProperty("m_StreamingMipmaps").boolValue = true;
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            Assert.That(input.streamingMipmaps, Is.True);
            second.sharedMaterial.mainTexture = input;
            if (transformed) second.sharedMaterial.mainTextureOffset = new Vector2(.25f, 0);
            var originalUV = first.GetComponent<MeshFilter>().sharedMesh.uv;
            var setting = root.AddComponent<TENORTextureOptimizer>();
            setting.OptimizeTextures = setting.ShareTextures = setting.PackMaterialTextures = false;
            setting.CreateBaseColorAtlas = true;
            setting.AtlasReference = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath)
                .transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            var shader = setting.AtlasReference.shader;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            Assert.That(first.sharedMaterial.shader, Is.SameAs(shader));
            Assert.That(first.sharedMaterial, Is.SameAs(second.sharedMaterial));
            if (transformed)
                Assert.That(first.sharedMaterial.mainTexture, Is.Not.SameAs(input));
            else
            {
                var output = (Texture2D)first.sharedMaterial.mainTexture;
                Assert.That(output, Is.EqualTo(input),
                    $"Expected the original {input.width}x{input.height} {input.format} texture, received {output.width}x{output.height} {output.format}.");
                Assert.That(first.GetComponent<MeshFilter>().sharedMesh.uv, Is.EqualTo(originalUV));
                Assert.That(second.GetComponent<MeshFilter>().sharedMesh.uv, Is.EqualTo(originalUV));
            }
        }

        [Test]
        public void AncestorFilterExcludesInvalidAtlasAndPreservesRenderer()
        {
            var red = Surface("Retained",Color.red);
            var texture = red.sharedMaterial.mainTexture;
            var branch = new GameObject("Filters");
            branch.transform.SetParent(root.transform, false);
            var ancestor = branch.AddComponent<ALTOOptimizationPlatformFilter>();
            ancestor.ApplyOnPlatforms = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android
                ? OptimizationPlatforms.PC : OptimizationPlatforms.Android;
            var child = new GameObject("Arbitrary name");
            child.transform.SetParent(branch.transform, false);
            var optimizer = child.AddComponent<TENORTextureOptimizer>();
            optimizer.ScopeRoot = root.transform;
            optimizer.CreateBaseColorAtlas = true;
            Assert.That(optimizer.AtlasReference, Is.Null);
            Assert.That(new SettingsOverview(optimizer).Rows.Count, Is.EqualTo(1));
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            Assert.That(red.sharedMaterial.mainTexture, Is.SameAs(texture));
            Assert.That(root.GetComponentsInChildren<ALTOMaterialAtlas>(true), Is.Empty);
            Assert.That(root.GetComponentsInChildren<TENORTextureOptimizer>(true), Is.Empty);
            Assert.That(root.GetComponentsInChildren<ALTOOptimizationPlatformFilter>(true), Is.Empty);
        }

        [Test]
        public void BaseColorAtlasIntegrationUsesFiltersWhenProfileNamesAreReversed()
        {
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Noname.ALTO.TexTransTool"))
                Assert.Ignore("Requires the supported TexTransTool backend.");
            var a = Surface("first",Color.red);
            var b = Surface("second",Color.blue);
            var settings = InstallerIntegration.Install(root);
            PrefabUtility.UnpackPrefabInstance(settings, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var profiles = settings.GetComponentsInChildren<TENORTextureOptimizer>(true);
            var atlasOwner = profiles.Single(p => p.CreateBaseColorAtlas);
            var reference = atlasOwner.AtlasReference;
            foreach (var profile in profiles)
            {
                var filter = profile.GetComponent<ALTOOptimizationPlatformFilter>();
                bool enabled = profile == atlasOwner;
                profile.name = enabled ? "PC" : "Mobile";
                filter.ApplyOnPlatforms = enabled ? OptimizationPlatforms.All : OptimizationPlatforms.None;
            }
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                AvatarProcessor.ProcessAvatar(root);
            Assert.That(a.sharedMaterial, Is.SameAs(b.sharedMaterial));
            Assert.That(a.sharedMaterial.shader, Is.SameAs(reference.shader));
            Assert.That(a.sharedMaterial.mainTexture.width, Is.EqualTo(128));
        }

        [TestCase(1)]
        [TestCase(2)]
        public void MobileAtlasIntegrationRespectsPageLimitAndKeepsRepeatedSourcesTogether(int limit)
        {
            RequireMobile();
            var a = Surface("red", Color.red, 2048);
            var b = Surface("blue", Color.blue, 2048);
            var c = Surface("green", Color.green);
            c.sharedMaterial.mainTexture = a.sharedMaterial.mainTexture;
            var mesh = c.GetComponent<MeshFilter>().sharedMesh;
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up, Vector3.right + Vector3.up };
            mesh.uv = new[] { new Vector2(.1f,.1f), new Vector2(.9f,.1f), new Vector2(.1f,.9f), new Vector2(.9f,.9f) };
            mesh.subMeshCount = 2;
            mesh.SetTriangles(new[] {0,1,2}, 0);
            mesh.SetTriangles(new[] {2,1,3}, 1);
            c.sharedMaterials = new[] { c.sharedMaterial, b.sharedMaterial };
            var settings = InstallerIntegration.Install(root);
            PrefabUtility.UnpackPrefabInstance(settings, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var profile = settings.transform.Find("Mobile").GetComponent<TENORTextureOptimizer>();
            Assert.That(profile.MaximumAtlasPages, Is.EqualTo(1));
            profile.MaximumAtlasPages = limit;
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                nadena.dev.ndmf.AvatarProcessor.ProcessAvatar(root);
            var pageA = (Texture2D)a.sharedMaterial.mainTexture;
            var pageB = (Texture2D)b.sharedMaterial.mainTexture;
            Assert.That(pageA == pageB, Is.EqualTo(limit == 1));
            Assert.That(c.sharedMaterials.Select(m => m.mainTexture), Is.EqualTo(new[] {pageA, pageB}));
            var output = c.GetComponent<MeshFilter>().sharedMesh;
            Assert.That(output.subMeshCount, Is.EqualTo(2));
            Assert.That(output.triangles.Length, Is.EqualTo(6));
            Assert.That(output.uv.All(uv => uv.x >= 0 && uv.y >= 0 && uv.x <= 1 && uv.y <= 1), Is.True);
            foreach (var page in new[] {pageA, pageB})
            {
                Assert.That(page.width, Is.EqualTo(2048));
                Assert.That(page.streamingMipmaps, Is.True);
                Assert.That(page.format, Is.EqualTo(TextureFormat.ASTC_6x6));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MobileAtlasIntegrationUsesOneOperationAndRetainsExplicitSettings(bool authored)
        {
            RequireMobile();
            var red = Surface("red", Color.red);
            var blue = Surface("blue", Color.blue);
            var excluded = Surface("kept", Color.green);
            var source = excluded.sharedMaterial.mainTexture;
            var oldUvs = excluded.GetComponent<MeshFilter>().sharedMesh.uv;
            var settings = InstallerIntegration.Install(root);
            // The SDK supplies an unpacked build clone to the NDMF processor.
            PrefabUtility.UnpackPrefabInstance(settings, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var mobile = settings.transform.Find("Mobile").GetComponent<TENORTextureOptimizer>();
            mobile.Quality = TextureQuality.Compact;
            mobile.PreserveTextures.Add((Texture2D)source);
            if (authored)
            {
                mobile.CreateBaseColorAtlas = false;
                var atlas = root.AddComponent<ALTOMaterialAtlas>();
                atlas.ApplyOnPlatforms = OptimizationPlatforms.Android | OptimizationPlatforms.IOS;
                atlas.TargetSelection = RendererSelectionMode.SelectedRenderers;
                atlas.TargetRenderers.Add(red);
                atlas.TargetRenderers.Add(blue);
                atlas.MergeGroups[0].ReferenceMaterial = settings.transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
                atlas.MergeGroups[0].AtlasSize = 256;
                atlas.MergeGroups[0].PaddingPixels = 4;
                atlas.MergeGroups[0].Compression = AtlasCompression.None;
            }
            using (new OverrideTemporaryDirectoryScope(buildFolder))
                nadena.dev.ndmf.AvatarProcessor.ProcessAvatar(root);
            Assert.That(red.sharedMaterial, Is.SameAs(blue.sharedMaterial));
            var output = (Texture2D)red.sharedMaterial.mainTexture;
            Assert.That(output.width, Is.EqualTo(authored ? 256 : 128));
            Assert.That(output.mipmapCount, Is.GreaterThan(1));
            Assert.That(output.streamingMipmaps, Is.True);
            Assert.That(output.format, Is.EqualTo(authored ? TextureFormat.RGBA32 : TextureFormat.ASTC_8x8));
            Assert.That(output.name, Does.Contain("TENOR"));
            Assert.That(excluded.sharedMaterial.mainTexture, Is.SameAs(source));
            Assert.That(excluded.GetComponent<MeshFilter>().sharedMesh.uv, Is.EqualTo(oldUvs));
            Assert.That(root.GetComponentsInChildren<ALTOMaterialAtlas>(true), Is.Empty);
            Assert.That(root.GetComponentsInChildren<TENORTextureOptimizer>(true), Is.Empty);
            Assert.That(root.GetComponentsInChildren<ALTOOptimizationPlatformFilter>(true), Is.Empty);
        }
    }
}
