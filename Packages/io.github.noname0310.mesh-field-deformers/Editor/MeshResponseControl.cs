using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    internal sealed class MeshResponseControl
    {
        private static readonly GUIContent Weight = new GUIContent("Weight",
            "Scale this garment's movement and its effect on the inner surface. Zero skips it entirely. " +
            "Partial weights can leave some of the original intersections.");
        private SMR held;
        private int hot;
        private float draft;

        private static readonly GUIContent Softness = new GUIContent("Softness Scale",
            "Multiply the softness from the rig and masks. One keeps the original values. " +
            "Lower values resist local dents. Zero holds this mesh in place.");

        internal bool Draw(SerializedProperty list, SMR renderer, bool outer, out float value)
        {
            var item = LayerMeshControl.Find(list, renderer);
            var property = item?.FindPropertyRelative(outer ? nameof(OuterMeshWeight.Weight) : LayerMeshControl.ScaleKey);
            float saved = property == null ? 1 : outer ? property.floatValue : 1 + property.floatValue;
            if (!float.IsFinite(saved))
                saved = 1;
            bool pending = held == renderer;
            value = pending ? draft : saved;
            var title = outer ? Weight : Softness;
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
                value = EditorGUI.Slider(rect, title, value, 0, outer ? 1 : 2);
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
                hot = GUIUtility.hotControl;
                draft = value;
                if (outer)
                    ContactDragPreview.ShowWeight(c, renderer, value);
                return false;
            }
            held = null;
            hot = 0;
            bool commit = float.IsFinite(value) && value != saved;
            ContactDragPreview.Release(c, commit);
            return commit;
        }

        internal static void SetWeight(SerializedProperty weights, SMR renderer, float value)
        {
            var item = LayerMeshControl.Find(weights, renderer);
            if (item == null)
            {
                if (value == 1)
                    return;
                weights.arraySize++;
                item = weights.GetArrayElementAtIndex(weights.arraySize - 1);
                item.FindPropertyRelative(nameof(OuterMeshWeight.Renderer)).objectReferenceValue = renderer;
            }
            item.FindPropertyRelative(nameof(OuterMeshWeight.Weight)).floatValue = Mathf.Clamp01(value);
        }
    }
}
