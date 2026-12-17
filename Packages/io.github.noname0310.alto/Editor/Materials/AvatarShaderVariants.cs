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

        internal static AvatarShaderVariants Capture(BuildTarget target)
        {
            // Only the SDK's standalone prefab bundle has this contract.
            // Manual bakes can be used in a scene. Do not specialize them.
            if (target != BuildTarget.StandaloneWindows64 || target != EditorUserBuildSettings.activeBuildTarget ||
                EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer ||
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

        private static bool Lightmap(string key) => key is "LIGHTMAP_ON" or "DYNAMICLIGHTMAP_ON" or
            "DIRLIGHTMAP_COMBINED" or "LIGHTMAP_SHADOW_MIXING" or "SHADOWS_SHADOWMASK";

        // The engine and a user-defined keyword can both be reported as
        // ShaderKeywordType.Plugin. Only narrow engine shorthand directives.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-MultipleProgramVariants-shortcuts.html
        internal AvatarShaderVariants ForPass(string source, PassType? type)
        {
            if ((!NoLightmaps && !NoInstancing) || string.IsNullOrEmpty(source)) return default;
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
            return unknown ? default : new AvatarShaderVariants(
                NoLightmaps && type == PassType.ForwardBase && forward && !customLightmap,
                NoInstancing && instancing && !customInstancing);
        }

        internal bool Excludes(string name) => NoLightmaps && Lightmap(name) || NoInstancing && name == "INSTANCING_ON";
        internal bool Excludes(LocalKeyword key) => !key.isDynamic && key.type == ShaderKeywordType.Plugin && Excludes(key.name);
    }
}
