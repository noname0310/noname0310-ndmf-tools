using System.IO;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using UnityEngine;

namespace Noname.AvatarTools.Osc
{
    [CustomEditor(typeof(OscAvatarStartup))]
    internal sealed class OscAvatarStartupEditor : UnityEditor.Editor
    {
        private SerializedProperty parameter, delay, synced, rows;
        private string script;
        private const float ObjectMinWidth = 80f;
        private const float RemoveWidth = 21f;

        private void OnEnable()
        {
            parameter = serializedObject.FindProperty(nameof(OscAvatarStartup.Parameter));
            delay = serializedObject.FindProperty(nameof(OscAvatarStartup.DelaySeconds));
            synced = serializedObject.FindProperty(nameof(OscAvatarStartup.Synced));
            rows = serializedObject.FindProperty(nameof(OscAvatarStartup.Targets));
            var package = PackageInfo.FindForAssembly(typeof(OscAvatarStartup).Assembly);
            if (package != null) script = Path.Combine(package.resolvedPath, "Tools", "Send-OscReady.ps1");
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            EditorGUILayout.PropertyField(parameter, new GUIContent("Ready Parameter", parameter.tooltip));
            EditorGUILayout.PropertyField(delay, new GUIContent("Wait Time (seconds)", delay.tooltip));
            EditorGUILayout.PropertyField(synced, new GUIContent("Sync Startup State", synced.tooltip));
            EditorGUILayout.HelpBox(synced.boolValue
                ? "Other players follow your startup state. Uses 2 synced bits."
                : "Only you wait for OSC. Other players always see Ready.", MessageType.Info);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Object Visibility", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Check each state in which the object should be active.", EditorStyles.wordWrappedMiniLabel);
            DrawTargets();
            EditorGUILayout.HelpBox("The first true signal switches to Ready, even after timeout. Stopping the sender does not reset the avatar.", MessageType.None);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("OSC Sender", EditorStyles.boldLabel);
            if (!StartupParameters.ValidName(parameter.stringValue))
            {
                EditorGUILayout.HelpBox("Choose a custom parameter name such as OSC/Ready. Omit the address prefix.", MessageType.Error);
            }
            else
            {
                EditorGUILayout.SelectableLabel("/avatar/parameters/" + parameter.stringValue, EditorStyles.textField,
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));
                using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(script)))
                {
                    if (GUILayout.Button("Copy PowerShell Command"))
                        EditorGUIUtility.systemCopyBuffer = $"& '{script.Replace("'", "''")}' -Parameter '{parameter.stringValue}'";
                }
            }
            serializedObject.ApplyModifiedProperties();
        }

        private void DrawTargets()
        {
            float line = EditorGUIUtility.singleLineHeight;
            var header = EditorGUILayout.GetControlRect(false, line);
            // Layout returns a placeholder width. Only vary horizontal spacing, never the requested row height.
            float columnWidth = Mathf.Clamp(Mathf.Floor((header.width - RemoveWidth - ObjectMinWidth) / 3), 18, 60);
            bool compact = columnWidth < 54;
            if (compact) columnWidth = Mathf.Min(columnWidth, 32);
            EditorGUI.LabelField(ObjectCell(header), "Object", EditorStyles.miniLabel);
            Heading(0, "Waiting", "W");
            Heading(1, "Ready", "R");
            Heading(2, "Timed Out", "T");

            for (int i = 0; i < rows.arraySize; i++)
            {
                var row = rows.GetArrayElementAtIndex(i);
                var rect = EditorGUILayout.GetControlRect(false, line);
                var field = ObjectCell(rect);
                EditorGUI.PropertyField(field, row.FindPropertyRelative(nameof(OscAvatarStartup.Target.Object)), GUIContent.none);
                var remove = new Rect(rect.xMax - RemoveWidth, rect.y, RemoveWidth, line);
                if (GUI.Button(remove, new GUIContent("-", "Remove this startup rule"), EditorStyles.miniButton))
                {
                    rows.DeleteArrayElementAtIndex(i);
                    break;
                }
                Checkbox(0, nameof(OscAvatarStartup.Target.Waiting));
                Checkbox(1, nameof(OscAvatarStartup.Target.Ready));
                Checkbox(2, nameof(OscAvatarStartup.Target.TimedOut));

                void Checkbox(int index, string name)
                {
                    var cell = Cell(rect, index);
                    cell.x = cell.center.x - 8;
                    cell.width = 16;
                    EditorGUI.PropertyField(cell, row.FindPropertyRelative(name), GUIContent.none);
                }
            }

            if (GUILayout.Button("Add Object"))
            {
                int index = rows.arraySize++;
                var row = rows.GetArrayElementAtIndex(index);
                row.FindPropertyRelative(nameof(OscAvatarStartup.Target.Object)).objectReferenceValue = null;
                row.FindPropertyRelative(nameof(OscAvatarStartup.Target.Waiting)).boolValue = false;
                row.FindPropertyRelative(nameof(OscAvatarStartup.Target.Ready)).boolValue = false;
                row.FindPropertyRelative(nameof(OscAvatarStartup.Target.TimedOut)).boolValue = true;
            }

            void Heading(int index, string title, string shortTitle)
            {
                var content = new GUIContent(compact ? shortTitle : title, title);
                EditorGUI.LabelField(Cell(header, index), content, EditorStyles.centeredGreyMiniLabel);
            }

            Rect ObjectCell(Rect area) =>
                new(area.x, area.y, Mathf.Max(0, area.width - RemoveWidth - 3 * columnWidth), line);

            Rect Cell(Rect area, int column) =>
                new(area.xMax - RemoveWidth - columnWidth * (3 - column), area.y, columnWidth, line);
        }
    }
}
