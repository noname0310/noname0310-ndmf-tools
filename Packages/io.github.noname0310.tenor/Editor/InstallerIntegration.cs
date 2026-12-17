using System;
using Noname.AvatarTools.Installer;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    internal static class InstallerIntegration
    {
        internal const string TemplatePath = TENORTextureOptimizer.SettingsTemplatePath;
        private const string ContextMenu = "GameObject/Noname/Install TENOR";
        private const string ToolsMenu = "Tools/Noname/TENOR/Install on Selected Avatar";

        [InitializeOnLoadMethod]
        private static void Register()
        {
            MaterialInstallerExtension.Register<TENORTextureOptimizer>("io.github.noname0310.tenor", "TENOR Texture Optimizer",
                "Install separate texture presets with platform filters. Small details may change. " +
                "For compatible ALTO groups, TENOR packs and compresses the atlas after mesh reduction.",
                OptimizationPlatforms.All,
                installWithAtlas: (avatar, platforms, pages) => Install(avatar, platforms, false, pages),
                readAtlasPages: setting => setting.OptimizeTextures || setting.ShareTextures ||
                    setting.PackMaterialTextures || setting.CreateBaseColorAtlas
                    ? Math.Max(1, setting.MaximumAtlasPages) : (int?)null);
        }

        private static bool Editable => !EditorApplication.isPlayingOrWillChangePlaymode &&
            !EditorApplication.isCompiling && !BuildPipeline.isBuildingPlayer;

        private static VRCAvatarDescriptor Avatar(GameObject selected)
        {
            if (selected == null || EditorUtility.IsPersistent(selected) || !selected.scene.IsValid() ||
                !selected.scene.isLoaded) return null;
            return selected.GetComponentInParent<VRCAvatarDescriptor>(true);
        }

        [MenuItem(ContextMenu, true)]
        [MenuItem(ToolsMenu, true)]
        private static bool CanInstall(MenuCommand command) =>
            Editable && Avatar(command.context as GameObject ?? Selection.activeGameObject) != null;

        [MenuItem(ContextMenu, false, 11)]
        [MenuItem(ToolsMenu, false, 11)]
        private static void InstallSelected(MenuCommand command)
        {
            var selected = command.context as GameObject ?? Selection.activeGameObject;
            try
            {
                var settings = Install(selected);
                Selection.activeGameObject = settings.gameObject;
                EditorGUIUtility.PingObject(settings.gameObject);
            }
            catch (InvalidOperationException e)
            {
                Debug.LogError("TENOR: " + e.Message, selected);
            }
        }

        // Shared by the independent command and ALTO. The caller owns
        // any surrounding Undo group and decides which object to select.
        internal static GameObject Install(GameObject selected, OptimizationPlatforms targets = OptimizationPlatforms.All,
            bool standaloneAtlas = true, int? atlasPages = null)
        {
            var descriptor = Avatar(selected);
            if (!Editable || descriptor == null)
                throw new InvalidOperationException("Select an avatar in a scene or Prefab Mode outside Play Mode.");
            var avatar = descriptor.gameObject;
            if (avatar.GetComponentsInChildren<VRCAvatarDescriptor>(true).Length != 1)
                throw new InvalidOperationException("Resolve nested avatar descriptors before installing TENOR.");
            var existing = avatar.GetComponentInChildren<TENORTextureOptimizer>(true);
            if (existing != null)
            {
                var container = avatar.transform.Find("TextureOptimizationSettings");
                return container != null && existing.transform.IsChildOf(container)
                    ? container.gameObject : existing.gameObject;
            }
            var template = AssetDatabase.LoadAssetAtPath<GameObject>(TemplatePath);
            if (template == null || template.GetComponentsInChildren<TENORTextureOptimizer>(true).Length != 2)
                throw new InvalidOperationException("The TENOR settings prefab is missing. Reinstall the package.");
            if (avatar.transform.Find(template.name) != null)
                throw new InvalidOperationException("An unrelated object named " + template.name + " already exists on this avatar.");
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(template, avatar.transform);
            if (instance == null) throw new InvalidOperationException("Could not instantiate the TENOR settings prefab.");
            try
            {
                foreach (var component in instance.GetComponentsInChildren<TENORTextureOptimizer>(true))
                {
                    var filter = component.GetComponent<ALTOOptimizationPlatformFilter>();
                    if (filter == null || !filter.enabled)
                        throw new InvalidOperationException("The TENOR settings prefab is missing a platform filter.");
                    component.ScopeRoot = avatar.transform;
                    var selectedPlatforms = filter.ApplyOnPlatforms & targets;
                    component.enabled = selectedPlatforms != OptimizationPlatforms.None;
                    if (component.enabled && selectedPlatforms != filter.ApplyOnPlatforms)
                    {
                        filter.ApplyOnPlatforms = selectedPlatforms;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(filter);
                    }
                    if (!standaloneAtlas) component.CreateBaseColorAtlas = false;
                    if (atlasPages.HasValue && (selectedPlatforms & (OptimizationPlatforms.Android | OptimizationPlatforms.IOS)) != 0)
                        component.MaximumAtlasPages = Math.Max(1, atlasPages.Value);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                }
                Undo.RegisterCreatedObjectUndo(instance, "Install TENOR");
                EditorSceneManager.MarkSceneDirty(avatar.scene);
                return instance;
            }
            catch
            {
                if (instance != null) Object.DestroyImmediate(instance);
                throw;
            }
        }
    }
}
