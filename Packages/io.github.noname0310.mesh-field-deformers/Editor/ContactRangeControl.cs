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

        internal void Slider(SerializedProperty property, string label, string hint, float maximum = 1,
                             int boundary = -1)
        {
            var c = (ContactDeformation)property.serializedObject.targetObject;
            var title = new GUIContent(label ?? property.displayName, hint ?? property.tooltip);
            string name = property.name;
            bool pending = slider == property.propertyPath;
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
            slider = property.propertyPath;
            if (name == nameof(ContactLayer.Attachment))
                return;
            var draft = new ContactDragPreview.Values(c);
            switch (name)
            {
                case nameof(ContactLayer.GapMm):
                    draft.LayerGaps = c.AdditionalLayers.ConvertAll(layer => layer.GapMm).ToArray();
                    draft.LayerGaps[boundary] = value;
                    break;
                case nameof(c.ClearanceMm): draft.Gap = value; break;
                case nameof(c.CompressionMm): draft.Inner = value; break;
                case nameof(c.FitStrength): draft.Fit = value; break;
                case nameof(c.Tension): draft.Tension = value; break;
                case nameof(c.VolumeRecovery): draft.Recovery = value; break;
            }
            ContactDragPreview.Show(c, draft);
        }

        // Every boundary uses the same native slider. The end of one row and
        // the start of the next are one coordinate. Preserve all other gaps
        // when either handle moves, including when translating an entire row.
        internal static float Position(float fit, float[] gaps, int layer)
        {
            if (layer == gaps.Length)
                return fit + gaps[gaps.Length - 1];
            for (int i = gaps.Length - 2; i >= layer; i--)
                fit -= gaps[i];
            return fit;
        }

        internal static void SetPair(ref float fit, float[] gaps, int layer, float lower, float upper)
        {
            if (layer == gaps.Length - 1)
                fit = lower;
            else
                fit += upper - Position(fit, gaps, layer + 1);
            gaps[layer] = Mathf.Max(0, upper - lower);
        }

        private float fit;
        private float[] gaps;

        internal void Draw(SerializedObject data)
        {
            var depth = data.FindProperty(nameof(ContactDeformation.CompressionMm));
            var clearance = data.FindProperty(nameof(ContactDeformation.ClearanceMm));
            var layers = data.FindProperty(nameof(ContactDeformation.AdditionalLayers));
            var c = (ContactDeformation)data.targetObject;
            int count = layers.arraySize;
            SerializedProperty Gap(int index) => index == count ? clearance :
                layers.GetArrayElementAtIndex(index).FindPropertyRelative(nameof(ContactLayer.GapMm));
            if (Event.current.rawType == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape ||
                gaps == null || gaps.Length != count + 1)
            {
                slider = null;
                drag = 0;
                ContactDragPreview.End(c);
                gaps = new float[count + 1];
            }
            bool pull = data.FindProperty(nameof(ContactDeformation.PullOuterMeshIn)).boolValue;
            if (drag == 0)
            {
                fit = -depth.floatValue;
                for (int i = 0; i <= count; i++)
                    gaps[i] = Mathf.Max(0, Gap(i).floatValue);
                extent = Mathf.Max(6, Mathf.Ceil(Mathf.Max(Mathf.Abs(Position(fit, gaps, 0)),
                                                          Mathf.Abs(fit + gaps[count]))));
            }
            if (count > 0)
                EditorGUILayout.LabelField(pull ? Title : new GUIContent("Minimum gaps (mm)"), EditorStyles.boldLabel);
            bool changed = false;
            for (int i = 0; i <= count; i++)
            {
                var gap = Gap(i);
                var label = Title;
                if (count > 0)
                {
                    string from = i == 0 ? "Base" : "Layer " + i;
                    string to = i == count ? "Outer" : "Layer " + (i + 1);
                    label = new GUIContent(from + " → " + to,
                        "The adjacent slider shares this surface. Moving the range keeps the other gaps unchanged.");
                }
                if (!pull)
                {
                    Slider(gap, count == 0 ? "Minimum gap (mm)" : label.text,
                           "Keep the garment in place. Set the minimum gap in millimeters.",
                           Mathf.Max(6, Mathf.Ceil(gap.floatValue)), i);
                    continue;
                }
                values[0] = Position(fit, gaps, i);
                values[1] = gaps[i];
                values[2] = Position(fit, gaps, i + 1);
                if (DrawPair(label, depth, gap) && float.IsFinite(values[0]) && float.IsFinite(values[2]))
                {
                    SetPair(ref fit, gaps, i, values[0], values[2]);
                    changed = true;
                    drag = GUIUtility.hotControl;
                }
            }
            if (!pull)
                return;
            if (drag != 0 && GUIUtility.hotControl == drag)
            {
                if (changed)
                {
                    var draft = new ContactDragPreview.Values(c) { Inner = fit, Gap = gaps[count] };
                    if (count > 0)
                    {
                        draft.LayerGaps = new float[count];
                        System.Array.Copy(gaps, draft.LayerGaps, count);
                    }
                    ContactDragPreview.Show(c, draft);
                }
            }
            else if (drag != 0 || changed)
            {
                bool commit = float.IsFinite(fit) && System.Array.TrueForAll(gaps, float.IsFinite);
                bool edited = false;
                if (commit)
                {
                    if (depth.floatValue != -fit)
                    {
                        depth.floatValue = -fit;
                        edited = true;
                    }
                    for (int i = 0; i <= count; i++)
                    {
                        var p = Gap(i);
                        if (Mathf.Approximately(p.floatValue, gaps[i]))
                            continue;
                        p.floatValue = gaps[i];
                        edited = true;
                    }
                }
                drag = 0;
                ContactDragPreview.Release(c, edited);
            }
            if (-Position(fit, gaps, 0) > Mathf.Max(.1f, c.MaximumIndentMm))
                EditorGUILayout.HelpBox("The inner target exceeds the indent limit. The requested gap may be " +
                                        "unreachable. Reduce the range or adjust Fit and contact.", MessageType.Warning);
        }

        private bool DrawPair(GUIContent label, SerializedProperty depth, SerializedProperty clearance)
        {
            // Use Unity's native range control, as in Post Processing's MinMaxDecorator.
            // https://github.com/Unity-Technologies/PostProcessing/blob/v2/PostProcessing/Editor/Decorators/Decorators.cs#L87-L93
            bool changed = false;
            var row = EditorGUILayout.GetControlRect();
            using (new EditorGUI.PropertyScope(row, label, depth))
            {
                EditorGUI.BeginChangeCheck();
                EditorGUI.MinMaxSlider(row, label, ref values[0], ref values[2], -extent, extent);
                if (EditorGUI.EndChangeCheck())
                {
                    values[1] = values[2] - values[0];
                    changed = true;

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

                }
            }
            return changed;
        }
    }
}
