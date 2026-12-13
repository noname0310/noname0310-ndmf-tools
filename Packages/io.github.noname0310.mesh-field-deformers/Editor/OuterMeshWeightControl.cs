using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    internal sealed class OuterMeshWeightControl
    {
        private static readonly GUIContent Title = new GUIContent("Weight",
            "Scale this garment's movement and its effect on the inner surface. Zero skips it entirely. " +
            "Partial weights can leave some of the original intersections.");
        private SMR held;
        private int hot;
        private float draft;

        internal static Rect Column(Rect row)
        {
            var width = Mathf.Clamp(row.width * .36f, 80, 146);
            return new Rect(row.xMax - width - 28, row.y, width, row.height);
        }

        internal static void Header(Rect row, string label)
        {
            var column = Column(row);
            row.xMax = column.xMin - 4;
            EditorGUI.LabelField(row, label, EditorStyles.boldLabel);
            EditorGUI.LabelField(column, Title, EditorStyles.miniBoldLabel);
        }

        internal void Draw(Rect rect, SerializedProperty weights, SMR renderer)
        {
            var c = (ContactDeformation)weights.serializedObject.targetObject;
            var item = renderer != null ? Find(weights, renderer) : null;
            var property = item?.FindPropertyRelative(nameof(OuterMeshWeight.Weight));
            float saved = property?.floatValue ?? 1;
            bool pending = renderer != null && held == renderer;
            float value = pending ? draft : saved;
            float oldWidth = EditorGUIUtility.fieldWidth;
            EditorGUI.BeginChangeCheck();
            using (new EditorGUI.DisabledScope(renderer == null))
            {
                if (property != null)
                    EditorGUI.BeginProperty(rect, GUIContent.none, property);
                try
                {
                    EditorGUIUtility.fieldWidth = 34;
                    value = EditorGUI.Slider(rect, value, 0, 1);
                }
                finally
                {
                    EditorGUIUtility.fieldWidth = oldWidth;
                    if (property != null)
                        EditorGUI.EndProperty();
                }
            }
            bool changed = EditorGUI.EndChangeCheck();
            if (renderer == null || (!changed && !pending))
                return;
            if (pending && Event.current.rawType == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                held = null;
                hot = 0;
                ContactDragPreview.End(c);
                return;
            }
            if (GUIUtility.hotControl != 0 && (!pending || GUIUtility.hotControl == hot))
            {
                if (!changed)
                    return;
                held = renderer;
                hot = GUIUtility.hotControl;
                draft = value;
                ContactDragPreview.ShowWeight(c, renderer, value);
                return;
            }
            held = null;
            hot = 0;
            bool commit = float.IsFinite(value) && value != saved;
            if (commit)
                Set(weights, renderer, value);
            ContactDragPreview.Release(c, commit);
        }

        private static SerializedProperty Find(SerializedProperty weights, SMR renderer)
        {
            for (int i = 0; i < weights.arraySize; i++)
            {
                var item = weights.GetArrayElementAtIndex(i);
                if (item.FindPropertyRelative(nameof(OuterMeshWeight.Renderer)).objectReferenceValue == renderer)
                    return item;
            }
            return null;
        }

        internal static void Set(SerializedProperty weights, SMR renderer, float value)
        {
            var item = Find(weights, renderer);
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

        internal static void Prune(SerializedProperty weights, SerializedProperty meshes)
        {
            for (int i = weights.arraySize - 1; i >= 0; i--)
            {
                var item = weights.GetArrayElementAtIndex(i);
                var r = item.FindPropertyRelative(nameof(OuterMeshWeight.Renderer)).objectReferenceValue;
                bool found = false;
                for (int j = 0; r != null && j < meshes.arraySize; j++)
                    if (meshes.GetArrayElementAtIndex(j).objectReferenceValue == r)
                    {
                        found = true;
                        break;
                    }
                if (!found)
                    weights.DeleteArrayElementAtIndex(i);
            }
        }
    }
}
