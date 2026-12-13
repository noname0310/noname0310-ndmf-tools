using nadena.dev.ndmf.runtime;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    [CustomEditor(typeof(NormalFieldOffset)), CanEditMultipleObjects]
    internal sealed class NormalFieldOffsetEditor : UnityEditor.Editor
    {
        private bool art;
        private readonly BoundaryPicker picker = new BoundaryPicker();
        private void OnSceneGUI() => picker.Scene(serializedObject);
        private void OnDisable() => picker.Clear();

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(NormalFieldOffset.TargetBody)));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(NormalFieldOffset.Offset)),
                                          new GUIContent("Offset (m)"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(NormalFieldOffset.MaxDistance)),
                                          new GUIContent("Max Distance (m)"));
            art = EditorGUILayout.Foldout(art, "Artist controls", true, EditorStyles.foldoutHeader);
            if (art)
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    bool Draw(string name, string label = null)
                    {
                        var p = serializedObject.FindProperty(name);
                        DeformerFields.Draw(p, label);
                        return p.propertyType == SerializedPropertyType.Boolean && p.boolValue;
                    }
                    Draw("ClothingNormalBlend", "Garment normal blend");
                    using (new EditorGUI.DisabledScope(serializedObject.FindProperty("MaxDistance").floatValue <= 0))
                    {
                        if (Draw("CustomDistanceFalloff"))
                            Draw("DistanceProfile", "Normalized distance profile");
                    }
                    if (Draw("OffsetEdges", "Adjust edges"))
                    {
                        Draw("ExtraEdgeOffset", "Extra edge offset (m)");
                        Draw("BoundarySelection");
                        if (!serializedObject.isEditingMultipleObjects)
                            picker.Draw(serializedObject,
                                        new[] { ((NormalFieldOffset)target).GetComponent<SkinnedMeshRenderer>() });
                        Draw("HemWidthMm", "Hem width (mm)");
                        Draw("EdgeFalloffMm", "Edge falloff (mm)");
                        Draw("EdgeProfile");
                    }
                    else
                        picker.Clear();
                    Draw("LimitToBones");
                    Draw("ProtectBones");
                    Draw("Masks");
                }
            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.HelpBox(
                "Moves this clothing mesh along the surface normals of Target Body. " +
                    "Positive values move outward, negative values move inward. 0.002 m = 2 mm.\n" +
                    "Enable NDMF Preview to see the result in the Scene view. The offset is " +
                    "applied on Play/build while preserving the original mesh.",
                MessageType.Info);

            foreach (NormalFieldOffset component in targets)
            {
                var request = new OffsetRequest(component.GetComponent<SkinnedMeshRenderer>(), component.TargetBody,
                                                component.Offset, component.MaxDistance, component);
                var error = NormalFieldProcessor.Validate(request);
                if (error != null)
                {
                    EditorGUILayout.HelpBox(error, MessageType.Warning);
                    continue;
                }
                var avatar = RuntimeUtil.FindAvatarInParents(component.transform);
                if (avatar != null && !component.TargetBody.transform.IsChildOf(avatar))
                    EditorGUILayout.HelpBox("Target Body must be a renderer within the same avatar.",
                                            MessageType.Error);
                if (NormalFieldOffsetPlugin.IsEditorOnly(component.TargetBody.transform))
                    EditorGUILayout.HelpBox("Target Body is on or under an EditorOnly object.", MessageType.Error);
            }
        }
    }
}
