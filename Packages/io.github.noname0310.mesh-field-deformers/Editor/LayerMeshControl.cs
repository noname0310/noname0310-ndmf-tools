using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // Expansion is editor state. Store only authored overrides, keyed by
    // renderer so a reordered or replaced row cannot inherit another fit.
    internal static class LayerMeshControl
    {
        private const string RendererKey = nameof(ContactLayerMeshSettings.Renderer);
        private const string FixKey = nameof(ContactLayerMeshSettings.FixInitialPenetration);
        private const string OverrideKey = nameof(ContactLayerMeshSettings.OverrideAttachment);
        private const string StrengthKey = nameof(ContactLayerMeshSettings.Attachment);
        internal const string ScaleKey = nameof(ContactLayerMeshSettings.SoftnessScaleDelta);
        internal const string PressureKey = nameof(ContactLayerMeshSettings.PressureWeightDelta);
        internal const string FollowersKey = nameof(ContactLayerMeshSettings.SurfaceFollowers);
        private static readonly GUIContent FollowerLabel = new GUIContent("Surface Followers",
            "Add a skinned mesh that follows this surface without pressing on it. Its own visibility is preserved.");
        private static readonly GUIContent Override = new GUIContent("Override Attachment",
            "Choose how closely this mesh follows the layer below it. The minimum gap still applies at zero.");
        private static readonly GUIContent Fix = new GUIContent("Fix Initial Penetration",
            "Let this mesh move outward where it starts inside the layer immediately below it. " +
            "Pins, maximum bulge and available space under outer garments limit the correction.");

        internal static void Foldout(Rect row, SerializedProperty item, SerializedProperty settings, bool outer)
        {
            bool assigned = item.objectReferenceValue != null;
            var entry = assigned ? Find(settings, item.objectReferenceValue) : null;
            bool active = entry != null && (entry.FindPropertyRelative(FollowersKey).arraySize != 0 || (outer
                ? entry.FindPropertyRelative(nameof(OuterMeshWeight.Weight)).floatValue != 1
                : entry.FindPropertyRelative(ScaleKey).floatValue != 0 || entry.FindPropertyRelative(PressureKey).floatValue != 0 ||
                  entry.FindPropertyRelative(FixKey).boolValue ||
                  entry.FindPropertyRelative(OverrideKey).boolValue));
            row.width = 24;
            // Unity draws the foldout triangle in the preceding indent.
            // Reserve that indent inside the layer's help box.
            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(!assigned))
                item.isExpanded = EditorGUI.Foldout(row, assigned && item.isExpanded,
                    new GUIContent(active && !item.isExpanded ? "•" : "", active ? "Mesh overrides are active" : "Mesh settings"), true);
        }

        internal static void Draw(SerializedProperty item, SerializedProperty settings, MeshResponseControl slider,
                                  float? inherited, bool pressing)
        {
            var renderer = item.objectReferenceValue as SMR;
            var entry = Find(settings, renderer);
            if (slider.Draw(settings, renderer, MeshResponseControl.Kind.Softness, out float scale))
            {
                entry ??= Set(settings, renderer, false, false, inherited ?? 1);
                entry.FindPropertyRelative(ScaleKey).floatValue = scale - 1;
            }
            if (!inherited.HasValue)
                return;
            if (pressing && slider.Draw(settings, renderer, MeshResponseControl.Kind.Pressure, out float weight))
            {
                entry ??= Set(settings, renderer, false, false, inherited.Value);
                entry.FindPropertyRelative(PressureKey).floatValue = weight - 1;
            }
            if (entry == null)
            {
                bool fix = EditorGUILayout.Toggle(Fix, false);
                bool custom = EditorGUILayout.Toggle(Override, false);
                if (fix || custom)
                    Set(settings, renderer, fix, custom, inherited.Value);
                return;
            }
            EditorGUILayout.PropertyField(entry.FindPropertyRelative(FixKey), Fix);
            var customAttachment = entry.FindPropertyRelative(OverrideKey);
            bool hadOverride = customAttachment.boolValue;
            EditorGUILayout.PropertyField(customAttachment, Override);
            if (customAttachment.boolValue)
            {
                var strength = entry.FindPropertyRelative(StrengthKey);
                if (!hadOverride)
                    strength.floatValue = inherited.Value;
                EditorGUILayout.PropertyField(strength);
            }
        }

        internal static SerializedProperty Find(SerializedProperty list, Object renderer)
        {
            for (int i = 0; i < list.arraySize; i++)
            {
                var entry = list.GetArrayElementAtIndex(i);
                if (entry.FindPropertyRelative(RendererKey).objectReferenceValue == renderer)
                    return entry;
            }
            return null;
        }

        internal static void DrawFollowers(SerializedProperty settings, SMR renderer, bool outer, float attachment)
        {
            var entry = Find(settings, renderer);
            var list = entry?.FindPropertyRelative(FollowersKey);
            int count = list?.arraySize ?? 0;
            EditorGUILayout.LabelField(FollowerLabel, EditorStyles.miniBoldLabel);
            for (int i = 0; i < count; i++)
            {
                var item = list.GetArrayElementAtIndex(i);
                var row = EditorGUILayout.GetControlRect();
                var remove = new Rect(row.xMax - 24, row.y, 24, row.height);
                row.xMax = remove.xMin - 4;
                EditorGUI.PropertyField(row, item, GUIContent.none);
                if (GUI.Button(remove, "−"))
                {
                    item.objectReferenceValue = null;
                    list.DeleteArrayElementAtIndex(i);
                    return;
                }
            }
            // Opening a foldout must not introduce a prefab override.
            void Append(SMR target)
            {
                if (target != null)
                {
                    if (target == renderer)
                        return;
                    for (int i = 0; i < count; i++)
                        if (list.GetArrayElementAtIndex(i).objectReferenceValue == target)
                            return;
                }
                if (entry == null)
                {
                    entry = outer ? MeshResponseControl.AddWeight(settings, renderer)
                                  : Set(settings, renderer, false, false, attachment);
                    list = entry.FindPropertyRelative(FollowersKey);
                }
                list.arraySize = count + 1;
                list.GetArrayElementAtIndex(count++).objectReferenceValue = target;
            }
            var add = EditorGUI.IndentedRect(EditorGUILayout.GetControlRect());
            if (GUI.Button(add, "+   Add renderer or drop here", EditorStyles.miniButton))
                Append(null);
            var e = Event.current;
            if (!add.Contains(e.mousePosition) || e.type != EventType.DragUpdated && e.type != EventType.DragPerform)
                return;
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                foreach (var obj in DragAndDrop.objectReferences)
                {
                    var go = obj is Component component ? component.gameObject : obj as GameObject;
                    if (go != null && !EditorUtility.IsPersistent(go))
                        foreach (var r in go.GetComponentsInChildren<SMR>(true))
                            if (r.sharedMesh != null)
                                Append(r);
                }
            }
            e.Use();
        }

        internal static SerializedProperty Set(SerializedProperty list, SMR renderer, bool fix, bool custom, float inherited)
        {
            if (renderer == null)
                return null;
            var entry = Find(list, renderer);
            if (entry == null)
            {
                int index = list.arraySize++;
                entry = list.GetArrayElementAtIndex(index);
                entry.FindPropertyRelative(RendererKey).objectReferenceValue = renderer;
                entry.FindPropertyRelative(ScaleKey).floatValue = 0;
                entry.FindPropertyRelative(PressureKey).floatValue = 0;
                entry.FindPropertyRelative(FollowersKey).ClearArray();
            }
            entry.FindPropertyRelative(FixKey).boolValue = fix;
            entry.FindPropertyRelative(OverrideKey).boolValue = custom;
            entry.FindPropertyRelative(StrengthKey).floatValue = inherited;
            return entry;
        }

        internal static void Prune(SerializedProperty settings, SerializedProperty meshes)
        {
            for (int i = settings.arraySize - 1; i >= 0; i--)
            {
                var target = settings.GetArrayElementAtIndex(i).FindPropertyRelative(RendererKey).objectReferenceValue;
                int j = 0;
                if (target != null)
                    while (j < meshes.arraySize && meshes.GetArrayElementAtIndex(j).objectReferenceValue != target)
                        j++;
                if (target == null || j == meshes.arraySize)
                    settings.DeleteArrayElementAtIndex(i);
            }
        }
    }
}
