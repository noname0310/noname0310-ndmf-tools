using System;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Noname.AvatarTools.Materials
{
    // This is a validation scope, not an IPreprocessShaders stripper. Unity
    // remains responsible for deciding what is actually put in the bundle.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/class-GraphicsSettings.html
    internal readonly struct AvatarShaderVariants
    {
        internal readonly bool NoLightmaps, NoInstancing;

        internal AvatarShaderVariants(bool noLightmaps, bool noInstancing)
        { NoLightmaps = noLightmaps; NoInstancing = noInstancing; }

        internal AvatarShaderVariants ForMaterial(bool instanced) =>
            instanced ? new AvatarShaderVariants(NoLightmaps, false) : this;

        internal static AvatarShaderVariants Capture(BuildTarget target, GameObject avatar, AvatarAnimationIndex animations)
        {
            // Only SDK callbacks reach this point. Apply on Play also goes
            // through the SDK, but its generated shaders belong to a live scene.
            // Direct NDMF bakes can be used elsewhere and keep all variants.
            if (target != BuildTarget.StandaloneWindows64 || target != EditorUserBuildSettings.activeBuildTarget ||
                BuildPipeline.isBuildingPlayer ||
                !Application.unityVersion.StartsWith("2022.3.", StringComparison.Ordinal) ||
                GraphicsSettings.currentRenderPipeline != null || GraphicsSettings.defaultRenderPipeline != null)
                return default;
            try
            {
                var apis = PlayerSettings.GetGraphicsAPIs(target);
                if (apis.Length != 1 || apis[0] != GraphicsDeviceType.Direct3D11) return default;
                using var settings = new SerializedObject(GraphicsSettings.GetGraphicsSettings());
                bool Mode(string property, string name)
                {
                    var p = settings.FindProperty(property);
                    return p != null && p.propertyType == SerializedPropertyType.Enum &&
                        p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length && p.enumNames[p.enumValueIndex] == name;
                }
                bool Disabled(string flag)
                {
                    var p = settings.FindProperty("m_LightmapKeep" + flag);
                    return p != null && p.propertyType == SerializedPropertyType.Boolean && !p.boolValue;
                }

                // Automatic stripping can depend on the loaded scene even for
                // AssetBundles. Never infer it just from the current renderer.
                bool EmptyLighting()
                {
                    var active = SceneManager.GetActiveScene();
                    if (!active.IsValid() || !active.isLoaded || Lightmapping.isRunning ||
                        Lightmapping.lightingDataAsset != null || LightmapSettings.lightmaps.Length != 0) return false;
                    for (int i = 0; i < SceneManager.sceneCount; i++)
                    {
                        var other = SceneManager.GetSceneAt(i);
                        if (other != active && (!other.isLoaded || other.rootCount != 0)) return false;
                    }
                    return true;
                }
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying)
                {
                    // A pending mode change can overlap an ordinary bake. Only
                    // narrow a clone already in the playing world, on the actual
                    // graphics backend used to inspect these programs.
                    if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode ||
                        avatar == null || !Application.IsPlaying(avatar) ||
                        SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return default;
                    return ForPlayMode(avatar, animations, avatar.scene == SceneManager.GetActiveScene() && EmptyLighting() &&
                        (LightmapSettings.lightProbes == null || LightmapSettings.lightProbes.count == 0));
                }
                bool plain = Mode("m_LightmapStripping", "Automatic") && EmptyLighting() ||
                    Mode("m_LightmapStripping", "Custom") && Disabled("Plain") && Disabled("DirCombined") &&
                    Disabled("DynamicPlain") && Disabled("DynamicDirCombined") && Disabled("ShadowMask") && Disabled("Subtractive");
                // A generated shader belongs only to the new materials. The
                // caller checks the instancing flag of those materials too.
                bool nonInstanced = Mode("m_InstancingStripping", "Strip All") || Mode("m_InstancingStripping", "Strip Unused");
                return new AvatarShaderVariants(plain, nonInstanced);
            }
            catch (Exception) { return default; }
        }

        // No player stripping assumptions in Play Mode. Retain mixed lighting
        // when any baked data, secondary scene or lightmap assignment could be
        // observed. A shader generated for these rows cannot be instanced unless
        // the material opts in. ForMaterial restores that inventory if it does.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Renderer-lightmapIndex.html
        // https://docs.unity3d.com/2022.3/Documentation/Manual/GPUInstancing.html
        internal static AvatarShaderVariants ForPlayMode(GameObject avatar, AvatarAnimationIndex animations, bool emptyLighting)
        {
            if (avatar == null || animations == null || animations.Avatar != avatar || animations.UnsafeReason != null)
                return default;
            if (!emptyLighting) return new AvatarShaderVariants(false, true);
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                if (renderer.lightmapIndex != -1 || renderer.realtimeLightmapIndex != -1)
                    return new AvatarShaderVariants(false, true);
            foreach (var use in animations.Bindings)
                if (use.Binding.propertyName.IndexOf("lightmap", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AvatarShaderVariants(false, true);
            return new AvatarShaderVariants(true, true);
        }

        private static bool Lightmap(string key) => key is "LIGHTMAP_ON" or "DYNAMICLIGHTMAP_ON" or
            "DIRLIGHTMAP_COMBINED" or "LIGHTMAP_SHADOW_MIXING" or "SHADOWS_SHADOWMASK";

        // The engine and a user-defined keyword can both be reported as
        // ShaderKeywordType.Plugin. Only narrow engine shorthand directives.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-MultipleProgramVariants-shortcuts.html
        internal AvatarShaderVariants ForPass(string source, PassType? type)
        {
            if ((!NoLightmaps && !NoInstancing) || string.IsNullOrEmpty(source)) return default;
            var available = PassDirectives(source);
            return new AvatarShaderVariants(
                NoLightmaps && type == PassType.ForwardBase && available.NoLightmaps,
                NoInstancing && available.NoInstancing);
        }

        // Only cache facts about the exact imported text. A shared program can
        // be used by several passes, materials and scenes with different
        // lightmap or instancing requirements. Reapply those checks on every hit.
        private static AvatarShaderVariants PassDirectives(string source)
        {
            const string kind = AnalysisCacheContracts.PassVariantDirectives;
            var cache = ContentFactCache.Shared;
            string key = ContentFactCache.Enabled && source.Length >= 16384
                ? cache.Key(kind, ContentFactCache.TextDigest(source)) : null;
            if (key != null && cache.TryRead(kind, key, reader => reader.ReadByte(), out byte flags) && flags <= 3)
                return new AvatarShaderVariants((flags & 1) != 0, (flags & 2) != 0);

            bool forward = false, instancing = false, customLightmap = false, customInstancing = false, unknown = false;
            void Visit(IEnumerable<PpInstruction> instructions, bool conditional)
            {
                foreach (var step in instructions)
                {
                    if (step.Directive == "conditional")
                    {
                        foreach (var branch in step.Branches) Visit(branch.Body, true);
                        continue;
                    }
                    if (step.Directive == "include_with_pragmas") { unknown = true; continue; }
                    if (step.Directive != "pragma" || step.Tokens.Length == 0) continue;
                    string name = step.Tokens[0].Text;
                    if (!conditional && name == "multi_compile_fwdbase") forward = true;
                    if (!conditional && name == "multi_compile_instancing") instancing = true;
                    foreach (var token in step.Tokens)
                    {
                        if (Lightmap(token.Text)) customLightmap = true;
                        if (token.Text == "INSTANCING_ON") customInstancing = true;
                    }
                }
            }
            try { Visit(new PpDocument("<shader bundle declarations>", source).Body, false); }
            catch (PpException) { return default; }
            if (unknown) return default;
            var result = new AvatarShaderVariants(forward && !customLightmap, instancing && !customInstancing);
            if (key != null)
                cache.Store(kind, key, writer => writer.Write((byte)((result.NoLightmaps ? 1 : 0) | (result.NoInstancing ? 2 : 0))));
            return result;
        }

        internal bool Excludes(string name) => NoLightmaps && Lightmap(name) || NoInstancing && name == "INSTANCING_ON";
        internal bool Excludes(LocalKeyword key) => !key.isDynamic && key.type == ShaderKeywordType.Plugin && Excludes(key.name);
    }
}
