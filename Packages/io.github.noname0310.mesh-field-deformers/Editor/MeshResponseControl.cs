using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    internal sealed class MeshResponseControl
    {
        internal enum Kind { Outer, Softness, Pressure }

        private const string PressureLabel = "Pressure Weight";
        private static readonly GUIContent OuterPressure = new GUIContent(PressureLabel,
            "Scale this garment's movement and its effect on the inner surface. Zero skips it entirely. " +
            "Partial weights can leave some of the original intersections.");
        private static readonly GUIContent LayerPressure = new GUIContent(PressureLabel,
            "Scale this mesh's own fit and pressure on the layers below. At zero it remains a passive layer " +
            "with its gap, attachment and response to outer garments.");
        private SMR held;
        private Kind heldKind;
        private int hot;
        private float draft;

        private static readonly GUIContent Softness = new GUIContent("Softness Scale",
            "Multiply the softness from the rig and masks. One keeps the original values. " +
            "Lower values resist local dents. Zero holds this mesh in place.");

        internal bool Draw(SerializedProperty list, SMR renderer, Kind kind, out float value)
        {
            var item = LayerMeshControl.Find(list, renderer);
            var (title, key) = kind switch
            {
                Kind.Outer => (OuterPressure, nameof(OuterMeshWeight.Weight)),
                Kind.Pressure => (LayerPressure, LayerMeshControl.PressureKey),
                _ => (Softness, LayerMeshControl.ScaleKey)
            };
            var property = item?.FindPropertyRelative(key);
            float saved = property == null ? 1 : kind == Kind.Outer ? property.floatValue : 1 + property.floatValue;
            if (!float.IsFinite(saved))
                saved = 1;
            bool pending = held == renderer && heldKind == kind;
            value = pending ? draft : saved;
            // GetControlRect returns a dummy width during Layout. Choose the
            // row count from the view so Layout and Repaint consume the same rects.
            if (EditorGUIUtility.currentViewWidth < 310)
            {
                EditorGUILayout.LabelField(title);
                title = GUIContent.none;
            }
            var rect = EditorGUILayout.GetControlRect();
            EditorGUI.BeginChangeCheck();
            if (property != null)
                EditorGUI.BeginProperty(rect, title, property);
            try
            {
                value = EditorGUI.Slider(rect, title, value, 0, kind == Kind.Softness ? 2 : 1);
            }
            finally
            {
                if (property != null)
                    EditorGUI.EndProperty();
            }
            bool changed = EditorGUI.EndChangeCheck();
            if (!changed && !pending)
                return false;
            var c = (ContactDeformation)list.serializedObject.targetObject;
            if (pending && Event.current.rawType == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                held = null;
                hot = 0;
                ContactDragPreview.End(c);
                return false;
            }
            if (GUIUtility.hotControl != 0 && (!pending || GUIUtility.hotControl == hot))
            {
                if (!changed)
                    return false;
                held = renderer;
                heldKind = kind;
                hot = GUIUtility.hotControl;
                draft = value;
                if (kind != Kind.Softness)
                    ContactDragPreview.ShowWeight(c, renderer, value);
                return false;
            }
            held = null;
            hot = 0;
            bool commit = float.IsFinite(value) && value != saved;
            ContactDragPreview.Release(c, commit);
            return commit;
        }

        internal static SerializedProperty AddWeight(SerializedProperty weights, SMR renderer)
        {
            int index = weights.arraySize++;
            var item = weights.GetArrayElementAtIndex(index);
            item.FindPropertyRelative(nameof(OuterMeshWeight.Renderer)).objectReferenceValue = renderer;
            item.FindPropertyRelative(nameof(OuterMeshWeight.Weight)).floatValue = 1;
            item.FindPropertyRelative(LayerMeshControl.FollowersKey).ClearArray();
            return item;
        }

        internal static void SetWeight(SerializedProperty weights, SMR renderer, float value)
        {
            var item = LayerMeshControl.Find(weights, renderer);
            if (item == null)
            {
                if (value == 1)
                    return;
                item = AddWeight(weights, renderer);
            }
            item.FindPropertyRelative(nameof(OuterMeshWeight.Weight)).floatValue = Mathf.Clamp01(value);
        }
    }
}
