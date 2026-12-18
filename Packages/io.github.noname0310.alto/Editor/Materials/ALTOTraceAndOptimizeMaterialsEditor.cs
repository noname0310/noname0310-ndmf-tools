using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    [CustomEditor(typeof(ALTOTraceAndOptimizeMaterials))]
    internal sealed class ALTOTraceAndOptimizeMaterialsEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var iterator = serializedObject.GetIterator();
            if (iterator.NextVisible(true))
            {
                do
                {
                    if (iterator.propertyPath == "m_Script") continue;
                    if (iterator.propertyPath == nameof(ALTOTraceAndOptimizeMaterials.ShareStreamingTextures))
                    {
                        if (serializedObject.FindProperty(nameof(ALTOTraceAndOptimizeMaterials.OptimizeTextureStorage)).boolValue)
                            using (new EditorGUI.IndentLevelScope()) EditorGUILayout.PropertyField(iterator);
                        continue;
                    }
                    if (iterator.propertyPath == nameof(ALTOTraceAndOptimizeMaterials.MergeStrategy))
                    {
                        if (!serializedObject.FindProperty(nameof(ALTOTraceAndOptimizeMaterials.MergeCompatibleMaterials)).boolValue) continue;
                        using (new EditorGUI.IndentLevelScope()) EditorGUILayout.PropertyField(iterator);
                        if (iterator.enumValueIndex == (int)MaterialMergeStrategy.MinimizeMaterialSlots)
                            EditorGUILayout.HelpBox("Fewer material slots can improve avatar ranking but increase GPU time. The original VRChat Safety Fallback must still match.", MessageType.Info);
                        continue;
                    }
                    EditorGUILayout.PropertyField(iterator, true);
                } while (iterator.NextVisible(false));
            }
            var settings = (ALTOTraceAndOptimizeMaterials)target;
            var scope = settings.ScopeRoot != null ? settings.ScopeRoot : settings.transform;
            EditorGUILayout.HelpBox("Mesh and skinned renderers in '" + scope.name + "', including generated renderers and safe material-swap clips, are considered. " +
                "Ordinary particle renderers can also share exact copies. Analysis covers the whole avatar. " +
                "Source assets, Material Variants, external readers and protected/shared animation interfaces remain intact.", MessageType.Info);
            if (serializedObject.FindProperty("BakeLilToonMainTextures").boolValue)
                EditorGUILayout.HelpBox("lilToon baking applies on PC and mobile. Static color correction and supported UV0 secondary layers use generated textures. " +
                    "Animated settings, custom shaders and unsupported effects are retained. Texture filtering, mipmaps and Safety Fallback appearance can differ. " +
                    "The build report lists baked and retained inputs.", MessageType.Info);
            serializedObject.ApplyModifiedProperties();
        }
    }
}
