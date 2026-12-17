using System;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Build;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed class InstallerTests
    {
        private Scene scene;
        private GameObject root;

        [SetUp]
        public void CreateAvatar()
        {
            scene = EditorSceneManager.NewPreviewScene();
            root = new GameObject("Avatar");
            SceneManager.MoveGameObjectToScene(root, scene);
            root.AddComponent<VRCAvatarDescriptor>();
        }

        [TearDown]
        public void Close()
        {
            if (root != null) Object.DestroyImmediate(root);
            if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
        }

        [Test]
        public void StandaloneInstallationUsesOneLinkedPrefabAndTwoExclusiveProfiles()
        {
            var child = new GameObject("Clothing");
            child.transform.SetParent(root.transform, false);
            var group = InstallerIntegration.Install(child);
            Assert.That(group.transform.parent, Is.SameAs(root.transform));
            Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(group), Is.EqualTo(InstallerIntegration.TemplatePath));
            Assert.That(AssetDatabase.GetDependencies(InstallerIntegration.TemplatePath).Any(p => p.StartsWith("Assets/")), Is.False);
            Assert.That(group.GetComponentsInChildren<ALTOOptimizationPlatformFilter>(true).Length, Is.EqualTo(2));
            var profiles = group.GetComponentsInChildren<TENORTextureOptimizer>(true);
            Assert.That(profiles.Select(x => x.name), Is.EquivalentTo(new[] { "PC", "Mobile" }));
            Assert.That(profiles.All(c => c.ScopeRoot == root.transform && c.Quality == TextureQuality.Balanced), Is.True);
            Assert.That(group.GetComponentInChildren<ALTOMaterialAtlas>(true), Is.Null);
            foreach (var platform in new[] { BuildTarget.StandaloneWindows64, BuildTarget.Android, BuildTarget.iOS })
            {
                var match = profiles.Single(c => OptimizationSettingsPreview.Includes(c, platform, out _));
                bool pc = platform == BuildTarget.StandaloneWindows64;
                Assert.That(match.name, Is.EqualTo(pc ? "PC" : "Mobile"));
                Assert.That(match.CreateBaseColorAtlas, Is.EqualTo(!pc));
                Assert.That(match.MaximumAtlasPages, Is.EqualTo(pc ? 2 : 1));
                var processor = new TextureProcessor(match);
                Assert.That(processor.DefaultAtlasMaterialConversion, Is.EqualTo(pc
                    ? AtlasMaterialConversionTiming.AfterGenerators : AtlasMaterialConversionTiming.BeforeGenerators));
                Assert.That(processor.ReplaceCoveredAtlases, Is.EqualTo(!pc));
                Assert.That(processor.LayoutAfterMeshReduction, Is.True);
                Assert.That(match.PackMaterialTextures, Is.EqualTo(pc));
            }
            Assert.That(profiles.Any(c => OptimizationSettingsPreview.Includes(c, BuildTarget.StandaloneOSX, out _)), Is.False);
            group.SetActive(false);
            profiles[1].Quality = TextureQuality.High;
            Assert.That(InstallerIntegration.Install(root), Is.SameAs(group));
            Assert.That(profiles[1].Quality, Is.EqualTo(TextureQuality.High));
            Assert.That(root.GetComponentsInChildren<TENORTextureOptimizer>(true).Length, Is.EqualTo(2));
        }

        [Test]
        public void IndependentInstallerOnlyWritesTheSelectedMobileBudget()
        {
            var group = InstallerIntegration.Install(root, OptimizationPlatforms.All, false, 3);
            foreach (var profile in group.GetComponentsInChildren<TENORTextureOptimizer>(true))
            {
                bool desktop = OptimizationSettingsPreview.Includes(profile, BuildTarget.StandaloneWindows64, out _);
                Assert.That(profile.MaximumAtlasPages, Is.EqualTo(desktop ? 2 : 3));
                Assert.That(profile.CreateBaseColorAtlas, Is.False);
            }
        }

        [Test]
        public void PresetOnlyPrefabOverridesShowTheirEffectiveSettingsBeforeEditing()
        {
            var settings = root.AddComponent<TENORTextureOptimizer>();
            using var edit = new SerializedObject(settings);
            edit.FindProperty(nameof(settings.Quality)).enumValueIndex = (int)TextureQuality.High;
            edit.ApplyModifiedProperties();
            edit.Update();
            var effective = settings.ResolveQuality();
            Assert.That(edit.FindProperty("Parameters.PixelsPerMeter").intValue, Is.EqualTo(effective.PixelsPerMeter));
            Assert.That(edit.FindProperty("Parameters.SmallDetailLoss").floatValue, Is.EqualTo(effective.SmallDetailLoss));
            edit.FindProperty("Parameters.SmallDetailLoss").floatValue = .19f;
            TENORTextureOptimizerEditor.SetPreset(edit, TextureQuality.Custom);
            edit.ApplyModifiedProperties();
            Assert.That(settings.ResolveQuality().SmallDetailLoss, Is.EqualTo(.19f));
            Assert.That(settings.ResolveQuality().PixelsPerMeter, Is.EqualTo(effective.PixelsPerMeter));
        }

        [TestCase(TextureQuality.High, 1600, 4096, AtlasCompression.High)]
        [TestCase(TextureQuality.Balanced, 640, 2048, AtlasCompression.Normal)]
        [TestCase(TextureQuality.Compact, 400, 1024, AtlasCompression.Low)]
        public void ChangingPresetAndThenAnIndividualSettingKeepsTheRestOfTheProfile(
            TextureQuality preset, int pixels, int size, AtlasCompression compression)
        {
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.MaximumAtlasPages = 1;
            using var edit = new SerializedObject(settings);
            TENORTextureOptimizerEditor.SetPreset(edit, preset);
            edit.ApplyModifiedProperties();
            Assert.That(settings.Parameters.PixelsPerMeter, Is.EqualTo(pixels));
            Assert.That((int)settings.Parameters.MaximumAtlasSize, Is.EqualTo(size));
            Assert.That(settings.Parameters.AtlasEncoding, Is.EqualTo(compression));
            edit.Update();
            edit.FindProperty("Parameters.PixelsPerMeter").intValue = 777;
            TENORTextureOptimizerEditor.SetPreset(edit, TextureQuality.Custom);
            edit.ApplyModifiedProperties();
            var resolved = settings.ResolveQuality();
            Assert.That(resolved.PixelsPerMeter, Is.EqualTo(777));
            Assert.That(resolved.AtlasEncoding, Is.EqualTo(compression));
            Assert.That(settings.MaximumAtlasPages, Is.EqualTo(1));
            settings.Parameters.PixelsPerMeter = 1;
            Assert.That(resolved.PixelsPerMeter, Is.EqualTo(777), "A build must snapshot the custom settings.");
            edit.Update();
            TENORTextureOptimizerEditor.SetPreset(edit, preset);
            edit.ApplyModifiedProperties();
            Assert.That(settings.Parameters.PixelsPerMeter, Is.EqualTo(pixels));
        }

        [Test]
        public void InstallerRespectsOuterPlatformRestrictionsAndALTOAtlasOptOut()
        {
            var group = InstallerIntegration.Install(root, OptimizationPlatforms.Android | OptimizationPlatforms.IOS, false);
            var profiles = group.GetComponentsInChildren<TENORTextureOptimizer>(true);
            Assert.That(profiles.Single(c => c.name == "PC").enabled, Is.False);
            var mobile = profiles.Single(c => c.enabled);
            Assert.That(mobile.CreateBaseColorAtlas, Is.False);
            var outer = group.AddComponent<ALTOOptimizationPlatformFilter>();
            outer.ApplyOnPlatforms = OptimizationPlatforms.IOS;
            Assert.That(OptimizationSettingsPreview.Includes(mobile, BuildTarget.Android, out _), Is.False);
            Assert.That(OptimizationSettingsPreview.Includes(mobile, BuildTarget.iOS, out _), Is.True);
            outer.enabled = false;
            Assert.That(OptimizationSettingsPreview.Includes(mobile, BuildTarget.Android, out _), Is.True);
            group.tag = "EditorOnly";
            Assert.That(OptimizationSettingsPreview.Includes(mobile, BuildTarget.Android, out _), Is.False);
        }

        [Test]
        public void InstallationDoesNotReplaceUnrelatedObjectsOrCrossNestedAvatars()
        {
            var other = new GameObject("TextureOptimizationSettings");
            other.transform.SetParent(root.transform, false);
            Assert.Throws<InvalidOperationException>(() => InstallerIntegration.Install(root));
            other.name = "Nested";
            other.AddComponent<VRCAvatarDescriptor>();
            Assert.Throws<InvalidOperationException>(() => InstallerIntegration.Install(root));
            Assert.That(root.GetComponentInChildren<TENORTextureOptimizer>(true), Is.Null);
        }

        [TestCase(OptimizationPlatforms.Android, BuildTarget.Android, BuildTarget.iOS)]
        [TestCase(OptimizationPlatforms.IOS, BuildTarget.iOS, BuildTarget.Android)]
        public void PartialInstallationNarrowsTheSharedFilterOnly(OptimizationPlatforms mask, BuildTarget active, BuildTarget inactive)
        {
            var settings = InstallerIntegration.Install(root, mask);
            var profile = settings.transform.Find("Mobile").GetComponent<TENORTextureOptimizer>();
            Assert.That(profile.GetComponent<ALTOOptimizationPlatformFilter>().ApplyOnPlatforms, Is.EqualTo(mask));
            Assert.That(OptimizationSettingsPreview.Includes(profile, active, out _), Is.True);
            Assert.That(OptimizationSettingsPreview.Includes(profile, inactive, out _), Is.False);
            Assert.That(profile.CreateBaseColorAtlas, Is.True);
            Assert.That(settings.transform.Find("PC").GetComponent<TENORTextureOptimizer>().enabled, Is.False);
        }

        [Test]
        public void ManualComponentIsPlatformNeutralAndFiltersOnlyLimitBuilds()
        {
            var optimizer = root.AddComponent<TENORTextureOptimizer>();
            var serialized = new SerializedObject(optimizer);
            Assert.That(serialized.FindProperty("ApplyOnPlatforms"), Is.Null);
            var summary = new SettingsOverview(optimizer);
            Assert.That(summary.Rows.Single().Name, Is.EqualTo("PC + Android + iOS"));
            var filter = root.AddComponent<ALTOOptimizationPlatformFilter>();
            filter.ApplyOnPlatforms = OptimizationPlatforms.Android;
            Assert.That(new SettingsOverview(optimizer).Rows.Single().Name, Is.EqualTo("Android"));
            filter.enabled = false;
            Assert.That(new SettingsOverview(optimizer).Rows.Single().Name, Is.EqualTo("PC + Android + iOS"));
            Assert.That(optimizer.CreateBaseColorAtlas, Is.False);
            Assert.That(optimizer.PackMaterialTextures, Is.True);
            optimizer.CreateBaseColorAtlas = true;
            Assert.Throws<InvalidOperationException>(() =>
                new TextureProcessor(optimizer).CreateDefaultAtlas(BuildTarget.StandaloneWindows64));
        }

        [Test]
        public void ReadOnlyOverviewResolvesSeparateAndroidAndIosAtlasOwners()
        {
            var mobile = InstallerIntegration.Install(root).transform.Find("Mobile").GetComponent<TENORTextureOptimizer>();
            var atlas = root.AddComponent<ALTOMaterialAtlas>();
            atlas.ApplyOnPlatforms = OptimizationPlatforms.Android;
            var summary = new SettingsOverview(mobile);
            Assert.That(summary.Rows.Count, Is.EqualTo(2));
            Assert.That(summary.Rows.Single(r => r.Name == "Android").Atlas, Is.SameAs(atlas));
            Assert.That(summary.Rows.Single(r => r.Name == "iOS").Atlas, Is.Null);
            Assert.That(summary.UsesDefault && summary.HasAtlas, Is.True);
            atlas.ApplyOnPlatforms |= OptimizationPlatforms.IOS;
            summary = new SettingsOverview(mobile);
            Assert.That(summary.Rows.Single().Name, Is.EqualTo("Android + iOS"));
            Assert.That(summary.UsesDefault, Is.False);
            atlas.enabled = false;
            Assert.That(new SettingsOverview(mobile).UsesDefault, Is.True);
        }

        [TestCase(TextureQuality.High, 4096, AtlasCompression.High)]
        [TestCase(TextureQuality.Balanced, 2048, AtlasCompression.Normal)]
        [TestCase(TextureQuality.Compact, 1024, AtlasCompression.Low)]
        public void BaseColorAtlasUsesTheSameOptionsOnEverySupportedTarget(TextureQuality quality, int size,
            AtlasCompression compression)
        {
            var settings = root.AddComponent<TENORTextureOptimizer>();
            settings.CreateBaseColorAtlas = true;
            settings.Quality = quality;
            var template = AssetDatabase.LoadAssetAtPath<GameObject>(InstallerIntegration.TemplatePath);
            var reference = template.transform.Find("Mobile").GetComponent<TENORTextureOptimizer>().AtlasReference;
            Assert.That(reference, Is.Not.Null);
            settings.AtlasReference = reference;
            var processor = new TextureProcessor(settings);
            Assert.That(processor.DefaultAtlasMaterialConversion, Is.EqualTo(AtlasMaterialConversionTiming.AfterGenerators));
            Assert.That(processor.ReplaceCoveredAtlases, Is.False);
            foreach (var platform in new[] { BuildTarget.StandaloneWindows64, BuildTarget.Android, BuildTarget.iOS })
            {
                var group = processor.CreateDefaultAtlas(platform);
                Assert.That(group.AtlasSize, Is.EqualTo(size));
                Assert.That(group.Compression, Is.EqualTo(compression));
                Assert.That(group.GenerateMipMaps, Is.True);
                Assert.That(group.TextureMappings.Single().SourceProperty, Is.EqualTo("_MainTex"));
                Assert.That(group.ReferenceMaterial, Is.SameAs(reference));
            }
            settings.CreateBaseColorAtlas = false;
            Assert.That(new TextureProcessor(settings).CreateDefaultAtlas(BuildTarget.Android), Is.Null);
        }
    }
}
