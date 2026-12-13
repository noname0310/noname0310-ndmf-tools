using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    [CustomPropertyDrawer(typeof(ContactRegion))]
    internal sealed class ContactRegionDrawer : PropertyDrawer
    {
        private static float Step => EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            if (!property.isExpanded)
                return Step;
            int rows = property.serializedObject.targetObject is NormalFieldOffset ? 9 : 10;
#if MFD_MASK_EDITOR
            if (property.FindPropertyRelative("Shape").enumValueIndex == (int)ContactRegionShape.Texture)
                rows++;
#endif
            float height = Step * rows;
            if (property.FindPropertyRelative("Shape").enumValueIndex != (int)ContactRegionShape.Texture)
                height += EditorGUI.GetPropertyHeight(property.FindPropertyRelative("Size")) -
                          EditorGUIUtility.singleLineHeight;
            return height;
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            EditorGUI.BeginProperty(position, label, property);
            var rect = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
            var nfo = property.serializedObject.targetObject as NormalFieldOffset;
            var ctrl = property.FindPropertyRelative("Control");
            string title = nfo != null && ctrl.enumValueIndex < 2 ? "Offset strength"
                                                                  : ctrl.enumDisplayNames[ctrl.enumValueIndex];
            property.isExpanded = EditorGUI.Foldout(rect, property.isExpanded, label.text + "   ·   " + title, true);
            if (property.isExpanded)
                using (new EditorGUI.IndentLevelScope())
                {
                    float oldWidth = EditorGUIUtility.labelWidth;
                    try
                    {
                        EditorGUIUtility.labelWidth =
                            Mathf.Max(15 * EditorGUI.indentLevel + 88, Mathf.Min(oldWidth, position.width - 100));
                        SerializedProperty Row(string name, string display = null, string hint = null)
                        {
                            rect.y += rect.height + EditorGUIUtility.standardVerticalSpacing;
                            var p = property.FindPropertyRelative(name);
                            rect.height = EditorGUI.GetPropertyHeight(p);
                            EditorGUI.PropertyField(rect, p, new GUIContent(display ?? p.displayName, hint ?? p.tooltip));
                            return p;
                        }
                        if (nfo != null)
                        {
                            rect.y += Step;
                            // Serialized value 0 (the default for new elements) means offset strength here.
                            ctrl.enumValueIndex = EditorGUI.IntPopup(
                                rect, "Control", ctrl.enumValueIndex == 1 ? 0 : ctrl.enumValueIndex,
                                new[] { "Offset strength", "Edge", "Pin" }, new[] { 0, 4, 5 });
                        }
                        else
                        {
                            Row("Control");
                            Row("Renderer");
                        }
                        Row("Operation");
                        Row("Value");
                        var shape = (ContactRegionShape)Row("Shape").enumValueIndex;
                        if (shape == ContactRegionShape.Texture)
                        {
                            Row("Mask");
                            Row("MaterialSlot");
                            Row("Channel");
#if MFD_MASK_EDITOR
                            rect.y += Step;
                            MaskIntegration.Draw(EditorGUI.IndentedRect(rect), property);
#endif
                        }
                        else
                        {
                            Row("Center", hint: "Required. Enable Scene view Gizmos and select the deformer or this Transform to see the mask.");
                            Row("Size", "Local size (m)", shape switch
                            {
                                ContactRegionShape.Sphere => "X sets the sphere diameter.",
                                ContactRegionShape.Capsule => "X sets the diameter and Y sets the total height along local Y.",
                                _ => "Full box dimensions along the local X, Y and Z axes."
                            });
                            Row("FeatherMm", "Feather (mm)", "Fade distance outside the shape in the center's local space.");
                        }
                        Row("Invert");
                    }
                    finally
                    {
                        EditorGUIUtility.labelWidth = oldWidth;
                    }
                }
            EditorGUI.EndProperty();
        }
    }
}
