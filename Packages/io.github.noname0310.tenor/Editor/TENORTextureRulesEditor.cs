using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    [CustomEditor(typeof(TENORTextureRules))]
    internal sealed class TENORTextureRulesEditor : Editor
    {
        // Only names go into the preset. A shared preset must not add a
        // dependency on the shader used to author it.
        [NonSerialized] private Shader example;

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var required = serializedObject.FindProperty(nameof(TENORTextureRules.RequiredProperties));
            var rules = serializedObject.FindProperty(nameof(TENORTextureRules.Rules));
            var asset = (TENORTextureRules)target;
            example = (Shader)EditorGUILayout.ObjectField(new GUIContent("Example Shader",
                "Use a shader to pick property names. This reference is not saved."), example, typeof(Shader), false);
            if (example != null)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    Pick(asset, true, required);
                    Pick(asset, false, rules);
                }
            }
            EditorGUILayout.Space();
            EditorGUILayout.PropertyField(required, true);
            if (required.arraySize == 0)
                EditorGUILayout.HelpBox("All shaders can match this preset. Add identifying properties to restrict it to a shader family.", MessageType.Info);
            else
            {
                for (int i = 0; i < required.arraySize; i++)
                {
                    string name = required.GetArrayElementAtIndex(i).stringValue.Trim();
                    if (name.Length == 0)
                    {
                        EditorGUILayout.HelpBox("A blank required property disables this preset. Fill it in or remove it.", MessageType.Warning);
                        break;
                    }
                    if (example != null && example.FindPropertyIndex(name) < 0)
                    {
                        EditorGUILayout.HelpBox($"The example shader has no {name} property. This preset will not apply to it.", MessageType.Warning);
                        break;
                    }
                }
            }
            EditorGUILayout.PropertyField(rules, true);
            EditorGUILayout.HelpBox("Preserve protects all uses of a texture. Use Blend Weight for continuous mixing and Mask for thresholds. Use Color or Normal for other surface slots. Assign this preset under Advanced > Texture Rule Presets.", MessageType.Info);
            var groups = serializedObject.FindProperty(nameof(TENORTextureRules.UV0Groups));
            EditorGUILayout.PropertyField(groups, new GUIContent("Mesh UV0 Groups", groups.tooltip), true);
            if (groups.isExpanded)
            {
                EditorGUILayout.HelpBox("Optional. Group surface slots that use the first mesh UV set. Enter exact property names. Leave screen-space effects, MatCaps and procedural lookups out.", MessageType.Info);
                if (required.arraySize == 0 && groups.arraySize > 0)
                    EditorGUILayout.HelpBox("Add a required property to enable these groups.", MessageType.Warning);
            }
            serializedObject.ApplyModifiedProperties();
        }

        private void Pick(TENORTextureRules asset, bool requirement, SerializedProperty list)
        {
            var rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            var label = new GUIContent(requirement ? "Add Requirement" : "Add Texture Rule");
            if (!EditorGUI.DropdownButton(rect, label, FocusType.Keyboard)) return;
            list.isExpanded = true;
            serializedObject.ApplyModifiedProperties();
            new Picker(asset, example, requirement).Show(rect);
        }

        internal static List<string> Available(TENORTextureRules asset, Shader shader, bool requirement)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (requirement)
            {
                foreach (var item in asset.RequiredProperties) used.Add(item?.Trim());
            }
            else
            {
                foreach (var entry in asset.Rules)
                    if (entry.Match == TextureRuleMatch.PropertyName) used.Add(entry.Pattern?.Trim());
            }
            var names = new List<string>();
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                if (!requirement && (shader.GetPropertyType(i) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(i) != TextureDimension.Tex2D)) continue;
                var name = shader.GetPropertyName(i);
                if (used.Add(name)) names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        internal static void Append(TENORTextureRules asset, bool requirement, string name)
        {
            if (asset == null || string.IsNullOrWhiteSpace(name)) return;
            Undo.RecordObject(asset, requirement ? "Add Required Property" : "Add Texture Rule");
            if (requirement) asset.RequiredProperties.Add(name);
            else asset.Rules.Add(new TextureInputRule(TextureRuleMatch.PropertyName, name, TextureRuleAction.Preserve));
            EditorUtility.SetDirty(asset);
        }

        private sealed class Picker : AdvancedDropdown
        {
            private readonly TENORTextureRules asset;
            private readonly bool requirement;
            private readonly List<string> names;

            internal Picker(TENORTextureRules asset, Shader shader, bool requirement) : base(new AdvancedDropdownState())
            {
                this.asset = asset;
                this.requirement = requirement;
                names = Available(asset, shader, requirement);
                minimumSize = new Vector2(290, 260);
            }

            protected override AdvancedDropdownItem BuildRoot()
            {
                var root = new AdvancedDropdownItem(requirement ? "Required Property" : "Texture Property");
                foreach (string name in names) root.AddChild(new AdvancedDropdownItem(name));
                if (names.Count == 0)
                    root.AddChild(new AdvancedDropdownItem("No more properties") { enabled = false });
                return root;
            }

            protected override void ItemSelected(AdvancedDropdownItem item)
            {
                if (names.Contains(item.name)) Append(asset, requirement, item.name);
            }
        }
    }

    [CustomPropertyDrawer(typeof(TextureInputRule))]
    internal sealed class TextureInputRuleDrawer : PropertyDrawer
    {
        private static bool HasScale(SerializedProperty property)
        {
            var action = property.FindPropertyRelative(nameof(TextureInputRule.Action));
            var match = property.FindPropertyRelative(nameof(TextureInputRule.Match));
            return !action.hasMultipleDifferentValues && !match.hasMultipleDifferentValues &&
                action.intValue == (int)TextureRuleAction.Normal && match.intValue == (int)TextureRuleMatch.PropertyName;
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label) =>
            EditorGUIUtility.singleLineHeight + (property.isExpanded
                ? (HasScale(property) ? 3 : 2) * (EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing) : 0);

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            using var scope = new EditorGUI.PropertyScope(position, label, property);
            var pattern = property.FindPropertyRelative(nameof(TextureInputRule.Pattern));
            var match = property.FindPropertyRelative(nameof(TextureInputRule.Match));
            var action = property.FindPropertyRelative(nameof(TextureInputRule.Action));
            var row = EditorGUI.IndentedRect(position);
            row.height = EditorGUIUtility.singleLineHeight;
            using var indent = new EditorGUI.IndentLevelScope(-EditorGUI.indentLevel);
            var right = row;
            right.width = Mathf.Min(105, row.width * .49f);
            right.x = row.xMax - right.width;
            var left = row;
            left.xMin += 12;
            left.xMax = Mathf.Max(left.xMin, right.x - 4);
            var name = string.IsNullOrWhiteSpace(pattern.stringValue) ? "New rule" : pattern.stringValue;
            bool open = property.isExpanded;
            bool hasScale = open && HasScale(property);
            property.isExpanded = EditorGUI.Foldout(left, open, new GUIContent(name, ((TextureRuleMatch)match.intValue).ToString()), true);
            EditorGUI.PropertyField(right, action, GUIContent.none);
            if (!open) return;
            row.y += row.height + EditorGUIUtility.standardVerticalSpacing;
            EditorGUI.PropertyField(row, match);
            row.y += row.height + EditorGUIUtility.standardVerticalSpacing;
            EditorGUI.PropertyField(row, pattern);
            if (hasScale)
            {
                row.y += row.height + EditorGUIUtility.standardVerticalSpacing;
                EditorGUI.PropertyField(row, property.FindPropertyRelative(nameof(TextureInputRule.NormalScale)));
            }
        }
    }
}
