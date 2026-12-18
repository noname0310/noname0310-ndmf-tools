using System.Linq;
using UnityEngine;
using UnityEditor;

namespace Noname.AvatarTools.Tenor
{
    [CustomEditor(typeof(TENORTextureOptimizer)), CanEditMultipleObjects]
    internal sealed class TENORTextureOptimizerEditor : Editor
    {
        private bool advanced;
        private SettingsOverview overview;
        private double refreshAt;

        private void OnEnable()
        {
            Undo.undoRedoPerformed += Invalidate;
            EditorApplication.hierarchyChanged += Invalidate;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= Invalidate;
            EditorApplication.hierarchyChanged -= Invalidate;
        }

        private void Invalidate() => refreshAt = 0;

        // The effective settings can explain a conflict, but never decide
        // which options a user is allowed to edit.
        private static void DrawOverview(SettingsOverview settings)
        {
            if (settings.Rows.Count == 0)
            {
                EditorGUILayout.HelpBox("The current filters or tags exclude this setting.", MessageType.Info);
                return;
            }
            foreach (var row in settings.Rows)
            {
                if (row.AtlasCount == 0 && row.Owners <= 1 && string.IsNullOrEmpty(row.Pending)) continue;
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    if (settings.Rows.Count > 1) EditorGUILayout.LabelField(row.Name, EditorStyles.boldLabel);
                    if (!string.IsNullOrEmpty(row.Pending)) EditorGUILayout.HelpBox(row.Pending, MessageType.Warning);
                    if (row.Owners > 1)
                        EditorGUILayout.HelpBox("Overlapping TENOR settings. Use an ALTO Optimization Platform Filter to separate them.", MessageType.Error);
                    if (row.AtlasCount > 1)
                    {
                        EditorGUILayout.HelpBox("Multiple ALTO Material Atlas components apply to this build.", MessageType.Error);
                        continue;
                    }
                    if (row.Atlas == null) continue;
                    bool delegated = row.Atlas.ExistingAtlases != ExistingAtlasPolicy.Chain &&
                        row.Atlas.MergeGroups is { Count: > 0 } && row.Atlas.MergeGroups.All(TextureProcessor.Compatible);
                    EditorGUILayout.LabelField(delegated
                        ? "ALTO selects the materials, size, padding and compression. TENOR packs surviving UVs within its page budget when the scopes match."
                        : "This atlas uses the standard ALTO layout. TENOR leaves its output textures intact.",
                        EditorStyles.wordWrappedMiniLabel);
                    if (GUILayout.Button("Select ALTO Material Atlas", EditorStyles.miniButton))
                    {
                        Selection.activeGameObject = row.Atlas.gameObject;
                        EditorGUIUtility.PingObject(row.Atlas);
                        GUIUtility.ExitGUI();
                    }
                    if (row.Atlas.MergeGroups == null || row.Atlas.MergeGroups.Count == 0)
                        EditorGUILayout.HelpBox("The active atlas has no material groups.", MessageType.Warning);
                    else foreach (var group in row.Atlas.MergeGroups)
                    {
                        if (group == null) continue;
                        int side = group.AtlasSize;
                        EditorGUILayout.LabelField(group.Name, side + " × " + side + "   " + group.Compression);
                        using (new EditorGUI.DisabledScope(true))
                            EditorGUILayout.ObjectField("Reference", group.ReferenceMaterial, typeof(Material), false);
                    }
                }
            }
        }

        internal static void SetPreset(SerializedObject settings, TextureQuality preset)
        {
            settings.FindProperty(nameof(TENORTextureOptimizer.Quality)).enumValueIndex = (int)preset;
            if (preset == TextureQuality.Custom) return;
            settings.FindProperty(nameof(TENORTextureOptimizer.Parameters)).boxedValue =
                TextureQualitySettings.Preset(preset);
        }

        private void DrawQuality()
        {
            var preset = serializedObject.FindProperty(nameof(TENORTextureOptimizer.Quality));
            var values = serializedObject.FindProperty(nameof(TENORTextureOptimizer.Parameters));
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(preset, new GUIContent("Quality Preset", preset.tooltip));
            if (EditorGUI.EndChangeCheck()) SetPreset(serializedObject, (TextureQuality)preset.enumValueIndex);
            values.isExpanded = EditorGUILayout.Foldout(values.isExpanded, "Quality Settings", true);
            if (!values.isExpanded) return;

            void Setting(string property, string label)
            {
                var field = values.FindPropertyRelative(property);
                EditorGUILayout.PropertyField(field, new GUIContent(label, field.tooltip));
            }
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            using (new EditorGUI.IndentLevelScope())
            {
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.LabelField("Resolution", EditorStyles.boldLabel);
                Setting(nameof(TextureQualitySettings.PixelsPerMeter), "Pixels Per Meter");
                Setting(nameof(TextureQualitySettings.MainMinimum), "Main Texture Minimum");
                Setting(nameof(TextureQualitySettings.OtherMinimum), "Other Texture Minimum");
                Setting(nameof(TextureQualitySettings.SmoothMipReduction), "Smooth Surface Mip Bias");
                Setting(nameof(TextureQualitySettings.DetailProtection), "Detail Protection");
                Setting(nameof(TextureQualitySettings.NormalMipTrials), "Normal Mip Trials");
                Setting(nameof(TextureQualitySettings.ImageMipReduction), "Initial Mip Reduction");

                EditorGUILayout.LabelField("Error Limits", EditorStyles.boldLabel);
                Setting(nameof(TextureQualitySettings.SurfaceError), "Surface Error Scale");
                Setting(nameof(TextureQualitySettings.ImageError), "Image Error Scale");
                Setting(nameof(TextureQualitySettings.MaskChannelTolerance), "Mask Channel Tolerance");
                Setting(nameof(TextureQualitySettings.SmallDetailLoss), "Small Detail Loss Limit");
                Setting(nameof(TextureQualitySettings.ProtectLocalDetail), "Strict Area Checks");
                Setting(nameof(TextureQualitySettings.AllowNativeHalfResolution), "Try Native Half Resolution");

                EditorGUILayout.LabelField("Candidate Scoring", EditorStyles.boldLabel);
                Setting(nameof(TextureQualitySettings.ScoreByBytes), "Score Native Images By Bytes");
                var bytes = values.FindPropertyRelative(nameof(TextureQualitySettings.ScoreByBytes));
                using (new EditorGUI.DisabledScope(!bytes.hasMultipleDifferentValues && bytes.boolValue))
                    Setting(nameof(TextureQualitySettings.ImageErrorCost), "Footprint Error Cost");
                Setting(nameof(TextureQualitySettings.EncodingErrorCost), "Encoding Error Cost");
                Setting(nameof(TextureQualitySettings.SampleCost), "Extra Sample Cost");
                Setting(nameof(TextureQualitySettings.AtlasDensityCost), "Atlas Density Cost");
                Setting(nameof(TextureQualitySettings.ExtraPageCost), "Extra Page Cost");

                EditorGUILayout.LabelField("Standalone Atlas", EditorStyles.boldLabel);
                Setting(nameof(TextureQualitySettings.MaximumAtlasSize), "Maximum Page Size");
                Setting(nameof(TextureQualitySettings.AtlasEncoding), "Compression");
                EditorGUILayout.LabelField("ALTO Material Atlas overrides these two values for its own groups.",
                    EditorStyles.wordWrappedMiniLabel);
                if (EditorGUI.EndChangeCheck()) SetPreset(serializedObject, TextureQuality.Custom);
            }
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            SerializedProperty Field(string name, string label = null)
            {
                var value = serializedObject.FindProperty(name);
                EditorGUILayout.PropertyField(value, new GUIContent(label ?? value.displayName, value.tooltip), true);
                return value;
            }
            static bool Shown(SerializedProperty property) => property.hasMultipleDifferentValues || property.boolValue;
            var enabledSetting = Field("m_Enabled", "Enable Texture Optimization");
            using (new EditorGUI.DisabledScope(!Shown(enabledSetting)))
            {
                DrawQuality();
                Field(nameof(TENORTextureOptimizer.MaximumAtlasPages), "Maximum Atlas Pages");
                Field(nameof(TENORTextureOptimizer.PreserveTextures), "Exclude Textures");
                if (Shown(Field(nameof(TENORTextureOptimizer.CreateBaseColorAtlas), "Create Standalone Atlas")))
                {
                    using (new EditorGUI.IndentLevelScope())
                    {
                        var reference = Field(nameof(TENORTextureOptimizer.AtlasReference), "Reference Material");
                        if (!reference.hasMultipleDifferentValues && (reference.objectReferenceValue is not Material mat ||
                            mat.shader == null || !mat.HasTexture("_MainTex")))
                            EditorGUILayout.HelpBox("Choose a reference material with a _MainTex property to use this atlas.", MessageType.Warning);
                        EditorGUILayout.HelpBox("TENOR chooses each image's resolution from the UV islands left after mesh reduction. " +
                            "The page limit may reduce detail. Only the base texture transfers to the reference material.", MessageType.Info);
                    }
                }
                advanced = EditorGUILayout.BeginFoldoutHeaderGroup(advanced, "Advanced");
                EditorGUILayout.EndFoldoutHeaderGroup();
                if (advanced)
                {
                    using (new EditorGUI.IndentLevelScope())
                    {
                        var scope = Field(nameof(TENORTextureOptimizer.ScopeRoot));
                        if (!scope.hasMultipleDifferentValues && scope.objectReferenceValue == null)
                            EditorGUILayout.HelpBox("An empty scope uses this object's subtree. Assign the avatar root to cover the entire avatar.", MessageType.Info);
                        if (Shown(serializedObject.FindProperty(nameof(TENORTextureOptimizer.CreateBaseColorAtlas))))
                        {
                            Field(nameof(TENORTextureOptimizer.MaterialConversion), "Material Conversion");
                            Field(nameof(TENORTextureOptimizer.ReplaceCoveredAtlases), "Replace Covered Atlases");
                            EditorGUILayout.HelpBox("Choose Before Generators if build tools discard unsupported shaders. " +
                                "UV packing still uses the final mesh. Replacement requires all users of an existing TexTransTool UV0 atlas to be included.", MessageType.Info);
                        }
                        bool optimize = Shown(Field(nameof(TENORTextureOptimizer.OptimizeTextures), "Optimize Individual Textures"));
                        if (optimize)
                        {
                            using (new EditorGUI.IndentLevelScope())
                                Field(nameof(TENORTextureOptimizer.StrictTextureSampling), "Require Proven Texture Sampling");
                        }
                        var rules = Field(nameof(TENORTextureOptimizer.TextureRuleSets), "Texture Rule Presets");
                        if (rules.isExpanded)
                            EditorGUILayout.HelpBox("Create a preset via Assets > Create > TENOR > Texture Rules and add it here. All matching presets apply. Preserve protects a texture across all its slots.", MessageType.Info);
                        bool views = Shown(Field(nameof(TENORTextureOptimizer.ShareTextures), "Share Across Materials")) &&
                            Shown(Field(nameof(TENORTextureOptimizer.ShareWithShaderDecoders), "Allow Shader Changes Across Draws"));
                        if (views)
                            EditorGUILayout.HelpBox("Separate draws can read different parts of a shared image. Validating a new shader can take tens of minutes. Successful checks are cached.", MessageType.Info);
                        bool merge = Shown(Field(nameof(TENORTextureOptimizer.PackMaterialTextures), "Pack Textures in Merged Draws"));
                        if (merge || views && optimize)
                        {
                            var fallback = Field(nameof(TENORTextureOptimizer.SafetyFallback), "VRChat Safety Fallback");
                            bool atlas = fallback.hasMultipleDifferentValues || fallback.enumValueIndex == (int)SafetyAppearance.Atlas;
                            if (atlas)
                                Field(nameof(TENORTextureOptimizer.AtlasSize), views && optimize ? "Fallback Texture Size" : "Fallback Atlas Size");
                            if (merge && (fallback.hasMultipleDifferentValues || fallback.enumValueIndex != (int)SafetyAppearance.PreserveOriginal))
                                Field(nameof(TENORTextureOptimizer.AllowSecondaryFallbackChanges), "Allow Secondary Fallback Changes");
                            if (views && optimize)
                                EditorGUILayout.HelpBox(atlas
                                    ? "Separate draws can share a main texture and keep smaller fallback images up to this size. TENOR includes these images in the memory cost."
                                    : "Separate draws keep the original main texture for safety fallback. Select Atlas to allow smaller fallback images.", MessageType.Info);
                            if (merge)
                                EditorGUILayout.HelpBox("Enable Merge Compatible Materials in ALTO to combine slots. Atlas and Color Only can change the appearance when custom shaders are blocked.", MessageType.Info);
                        }
                        EditorGUILayout.LabelField("Shader changes require a supported graphics API. Use an ALTO Optimization Platform Filter to limit where these settings apply.", EditorStyles.wordWrappedMiniLabel);
                    }
                }
            }
            if (serializedObject.ApplyModifiedProperties()) Invalidate();
            if (!serializedObject.isEditingMultipleObjects && enabledSetting.boolValue)
            {
                // Resolve the read-only summary only while the inspector is open.
                if (overview == null || Event.current.type == EventType.Layout && EditorApplication.timeSinceStartup >= refreshAt)
                {
                    overview = new SettingsOverview((TENORTextureOptimizer)target);
                    refreshAt = EditorApplication.timeSinceStartup + 1;
                }
                DrawOverview(overview);
            }
        }
    }
}
