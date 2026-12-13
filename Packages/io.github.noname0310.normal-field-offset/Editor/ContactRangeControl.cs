using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal sealed class ContactRangeControl
    {
        private static readonly GUIContent Title = new GUIContent(
            "Contact Range (mm)",
            "Zero is the original inner surface. Drag between the handles to shift both targets. " +
                "Move left to indent, right to expand. Softness, tension and available travel limit the result.");
        private static readonly GUIContent[] Labels = {
            new GUIContent("Inner", "Inner target relative to the original surface, in millimeters."),
            new GUIContent("Gap", "Minimum separation. Changing the gap holds the inner target in place."),
            new GUIContent("Outer", "Outer target relative to the original inner surface, in millimeters.")
        };
        private readonly float[] values = new float[3];
        private int drag;
        private float extent;
        private string slider;
        private float held;

        internal void Slider(SerializedProperty property, string label, string hint, float maximum = 1)
        {
            var c = (ContactDeformation)property.serializedObject.targetObject;
            var title = new GUIContent(label ?? property.displayName, hint ?? property.tooltip);
            string name = property.name;
            bool pending = slider == name;
            bool expansion = name == nameof(ContactDeformation.CompressionMm);
            float value = pending ? held : expansion ? Mathf.Max(0, -property.floatValue) : property.floatValue;
            var rect = EditorGUILayout.GetControlRect();
            using var scope = new EditorGUI.PropertyScope(rect, title, property);
            EditorGUI.BeginChangeCheck();
            value = EditorGUI.Slider(rect, title, value, 0, maximum);
            bool changed = EditorGUI.EndChangeCheck();
            if (!pending && !changed)
                return;
            if (GUIUtility.hotControl == 0)
            {
                if (expansion)
                    value = -value;
                bool commit = value != property.floatValue;
                property.floatValue = value;
                slider = null;
                ContactDragPreview.Release(c, commit);
                return;
            }
            if (!changed)
                return;
            held = value;
            slider = name;
            var draft = new ContactDragPreview.Values(c);
            switch (name)
            {
                case nameof(c.ClearanceMm): draft.Gap = value; break;
                case nameof(c.CompressionMm): draft.Inner = value; break;
                case nameof(c.FitStrength): draft.Fit = value; break;
                case nameof(c.Tension): draft.Tension = value; break;
                case nameof(c.VolumeRecovery): draft.Recovery = value; break;
            }
            ContactDragPreview.Show(c, draft);
        }

        internal void Draw(SerializedObject data)
        {
            var depth = data.FindProperty(nameof(ContactDeformation.CompressionMm));
            var clearance = data.FindProperty(nameof(ContactDeformation.ClearanceMm));
            var c = (ContactDeformation)data.targetObject;
            if (Event.current.rawType == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                slider = null;
                drag = 0;
                ContactDragPreview.End(c);
            }
            if (!data.FindProperty(nameof(ContactDeformation.PullOuterMeshIn)).boolValue)
            {
                Slider(clearance, "Minimum gap (mm)",
                       "Leave the garment in place. Make room by moving the inner surface away from it.",
                       Mathf.Max(6, Mathf.Ceil(clearance.floatValue)));
                return;
            }
            if (drag == 0)
            {
                values[0] = -depth.floatValue;
                values[1] = Mathf.Max(0, clearance.floatValue);
                values[2] = values[0] + values[1];
                extent = Mathf.Max(6, Mathf.Ceil(Mathf.Max(Mathf.Abs(values[0]), Mathf.Abs(values[2]))));
            }

            // Use Unity's native range control, as in Post Processing's MinMaxDecorator.
            // https://github.com/Unity-Technologies/PostProcessing/blob/v2/PostProcessing/Editor/Decorators/Decorators.cs#L87-L93
            bool changed = false;
            var row = EditorGUILayout.GetControlRect();
            using (new EditorGUI.PropertyScope(row, Title, depth))
            {
                EditorGUI.BeginChangeCheck();
                EditorGUI.MinMaxSlider(row, Title, ref values[0], ref values[2], -extent, extent);
                if (EditorGUI.EndChangeCheck())
                {
                    values[1] = values[2] - values[0];
                    changed = true;
                    drag = GUIUtility.hotControl;
                }
            }

            var fields = EditorGUILayout.GetControlRect(false);
            using (new EditorGUI.PropertyScope(fields, GUIContent.none, clearance))
            {
                float before = values[1];
                EditorGUI.BeginChangeCheck();
                EditorGUI.MultiFloatField(fields, Labels, values);
                if (EditorGUI.EndChangeCheck())
                {
                    if (values[1] != before)
                    {
                        values[1] = Mathf.Max(0, values[1]);
                        values[2] = values[0] + values[1];
                    }
                    else
                    {
                        values[0] = Mathf.Min(values[0], values[2]);
                        values[1] = values[2] - values[0];
                    }
                    changed = true;
                    drag = GUIUtility.hotControl;
                }
            }
            if (drag != 0 && GUIUtility.hotControl == drag)
            {
                if (changed)
                    ContactDragPreview.Show(c, new ContactDragPreview.Values(c) { Inner = values[0], Gap = values[1] });
            }
            else if (drag != 0 || changed)
            {
                bool commit = float.IsFinite(values[0]) && float.IsFinite(values[1]) && float.IsFinite(values[2]) &&
                              (-values[0] != depth.floatValue || values[1] != clearance.floatValue);
                if (commit)
                {
                    depth.floatValue = -values[0];
                    clearance.floatValue = values[1];
                }
                drag = 0;
                ContactDragPreview.Release(c, commit);
            }
            if (-values[0] > Mathf.Max(.1f, c.MaximumIndentMm))
                EditorGUILayout.HelpBox("The inner target exceeds the indent limit. The requested gap may be " +
                                        "unreachable. Reduce the range or adjust Fit and contact.", MessageType.Warning);
        }
    }
}
