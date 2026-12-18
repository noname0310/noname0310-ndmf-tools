using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // A scripted importer can publish its ShaderLab input as a sibling TextAsset.
    // Treat that text as a proposal. Validate the imported state and every native
    // pass before using its layout, including passes reached through UsePass.
    // Scope the result to one immutable material-analysis snapshot.
    internal sealed class MaterialShaderSources
    {
        private readonly Dictionary<Shader, string> imported = new();

        internal bool TryRead(Shader shader, out string text, out string path)
        {
            if (ShaderBuildSource.TryRead(shader, out text, out path)) return true;
            if (shader == null || string.IsNullOrEmpty(path)) return false;
            if (!imported.TryGetValue(shader, out text))
                imported.Add(shader, text = ReadImported(shader));
            return text != null;
        }

        private static string ReadImported(Shader shader)
        {
            string asset = AssetDatabase.GetAssetPath(shader);
            if (string.IsNullOrEmpty(asset) || !AssetDatabase.IsMainAsset(shader) ||
                AssetImporter.GetAtPath(asset) is not UnityEditor.AssetImporters.ScriptedImporter ||
                ShaderUtil.ShaderHasError(shader)) return null;
            string candidate = null;
            foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(asset))
            {
                if (obj is not TextAsset source) continue;
                string value = source.text;
                if (!Declares(value, shader.name)) continue;
                if (candidate != null) return null;
                candidate = value;
            }
            return candidate != null && Verify(shader, candidate, asset) ? candidate : null;
        }

        private static bool Declares(string text, string name)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4 * 1024 * 1024 ||
                !text.Contains("\"" + name + "\"")) return false;
            var tokens = PpLexer.Lex(text);
            int i = 0;
            while (i < tokens.Count && tokens[i].Kind == PpTokenKind.Newline) i++;
            if (i >= tokens.Count || !string.Equals(tokens[i++].Text, "Shader", StringComparison.OrdinalIgnoreCase)) return false;
            while (i < tokens.Count && tokens[i].Kind == PpTokenKind.Newline) i++;
            return i < tokens.Count && tokens[i].Text == "\"" + name + "\"";
        }

        // CreateShaderAsset has no source directory. Qualify literal local
        // includes for this comparison only, without shifting line numbers.
        private static string Qualify(string text, string directory)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("include")) return text;
            var tokens = PpLexer.Lex(text, trackOffsets: true);
            StringBuilder output = null;
            int cursor = 0;
            for (int i = 0; i + 2 < tokens.Count; i++)
            {
                if (tokens[i].Text != "#" || tokens[i + 1].Text != "include") continue;
                var token = tokens[i + 2];
                if (token.Kind != PpTokenKind.String || token.Text.Length < 3 || token.Text[0] != '"') continue;
                string include = token.Text.Substring(1, token.Text.Length - 2);
                if (Path.IsPathRooted(include) || include.Contains("\\") || include.StartsWith("Assets/", StringComparison.Ordinal) ||
                    include.StartsWith("Packages/", StringComparison.Ordinal)) continue;
                string local = directory + "/" + include;
                string file = ShaderPropertyUsage.PhysicalPath(local);
                if (file == null || !File.Exists(file)) continue;
                output ??= new StringBuilder(text.Length + 128);
                output.Append(text, cursor, token.Offset - cursor).Append('"').Append(local).Append('"');
                cursor = token.Offset + token.Length;
            }
            return output == null ? text : output.Append(text, cursor, text.Length - cursor).ToString();
        }

        internal static bool Verify(Shader shader, string source, string asset)
        {
            if (!Application.unityVersion.StartsWith("2022.3.", StringComparison.Ordinal) ||
                !Declares(source, shader.name)) return false;
            string directory = Path.GetDirectoryName(asset)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory)) return false;
            var rebuilt = ShaderUtil.CreateShaderAsset(Qualify(source, directory), false);
            if (rebuilt == null || rebuilt == shader || EditorUtility.IsPersistent(rebuilt)) return false;
            try
            {
                if (ShaderUtil.ShaderHasError(rebuilt) || rebuilt.name != shader.name ||
                    !SameDeclaration(shader, rebuilt)) return false;
                var left = ShaderUtil.GetShaderData(shader);
                var right = ShaderUtil.GetShaderData(rebuilt);
                if (left.SerializedSubshaderCount == 0 || left.SerializedSubshaderCount > left.SubshaderCount ||
                    right.SerializedSubshaderCount != left.SerializedSubshaderCount || right.SubshaderCount != left.SubshaderCount) return false;
                for (int s = 0; s < left.SerializedSubshaderCount; s++)
                {
                    var a = left.GetSerializedSubshader(s);
                    var b = right.GetSerializedSubshader(s);
                    if (a.PassCount != b.PassCount) return false;
                    for (int i = 0; i < a.PassCount; i++)
                    {
                        var from = a.GetPass(i);
                        var to = b.GetPass(i);
                        if (from.Name != to.Name || from.IsGrabPass || to.IsGrabPass) return false;
                        string original = from.SourceCode;
                        // A referenced UsePass still belongs to its original importer.
                        // Only locally compiled passes can contain qualified includes.
                        string copy = to.SourceCode;
                        if (string.IsNullOrEmpty(original) || original != copy && Qualify(original, directory) != copy) return false;
                    }
                }
                return true;
            }
            finally { Object.DestroyImmediate(rebuilt); }
        }

        private static bool SameDeclaration(Shader original, Shader rebuilt)
        {
            using var a = new SerializedObject(original);
            using var b = new SerializedObject(rebuilt);
            using var left = a.FindProperty("m_ParsedForm");
            using var right = b.FindProperty("m_ParsedForm");
            if (left == null || right == null || left.FindPropertyRelative("m_SubShaders") == null) return false;
            using var end = left.GetEndProperty();
            using var otherEnd = right.GetEndProperty();
            bool enter = true;
            while (true)
            {
                bool l = left.Next(enter) && !SerializedProperty.EqualContents(left, end);
                bool r = right.Next(enter) && !SerializedProperty.EqualContents(right, otherEnd);
                if (!l || !r) return l == r;
                if (left.propertyPath != right.propertyPath || left.propertyType != right.propertyType) return false;
                if (SerializedProperty.DataEquals(left, right)) { enter = false; continue; }
                // This importer-local identifier changes with include spelling.
                // The associated program text is independently compared above.
                enter = left.propertyType == SerializedPropertyType.Generic;
                if (!enter && !(left.propertyType == SerializedPropertyType.Integer &&
                    left.propertyPath.EndsWith(".m_State.gpuProgramID", StringComparison.Ordinal))) return false;
            }
        }
    }
}
