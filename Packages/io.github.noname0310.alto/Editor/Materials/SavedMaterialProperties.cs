using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // Design reference: AAO 1.9.20 RemoveUnusedMaterialProperties/RemoveUnusedMaterialTextures.
    // Independently implemented absence analysis across shader branches, dependencies and
    // VRChat fallback inputs. Only generated copies are changed; variants remain untouched.
    internal static class SavedMaterialProperties
    {
        private static readonly string[] Arrays = { "m_TexEnvs", "m_Floats", "m_Colors", "m_Ints" };
        private static readonly HashSet<string> EditorLabels = new(StringComparer.Ordinal) { "m_Name" };

        // Material.GetTexture returns null for both empty and unresolved
        // references. Assigning the instance ID through the public setter also
        // erases an unresolved PPtr. Copy only that serialized leaf onto the
        // corresponding alias in the disposable destination. Never edit a source.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SerializedObject.CopyFromSerializedProperty.html
        internal static void CopyEmptyTexture(Material source, string name, Material destination, string alias)
        {
            const string path = "m_SavedProperties.m_TexEnvs";
            const string leaf = "second.m_Texture";
            int Find(SerializedProperty entries, string property)
            {
                int found = -1;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    if (entries.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue != property) continue;
                    if (found != -1) throw new InvalidOperationException("duplicate texture entry " + property);
                    found = i;
                }
                return found;
            }
            if (source.GetTexture(name) is not null || destination.GetTexture(alias) is not null)
                throw new InvalidOperationException("texture reference changed during binding: " + name);
            using var original = new SerializedObject(source);
            var inputs = original.FindProperty(path);
            int from = Find(inputs, name);
            if (from < 0) return;
            var texture = inputs.GetArrayElementAtIndex(from).FindPropertyRelative(leaf);
            int id = texture.objectReferenceInstanceIDValue;
            if (id == 0) return;
            // A destroyed live Texture can keep its former GPU binding on the
            // source material even after GetTexture returns null. A clone then
            // uses the built-in default. Only route a genuinely missing asset
            // with a persistent identity, never a destroyed runtime object.
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(id, out string guid, out long local) ||
                local == 0 || !Guid.TryParseExact(guid, "N", out var asset) || asset == Guid.Empty ||
                !string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(guid)))
                throw new InvalidOperationException("unresolved live texture " + name);
            using var output = new SerializedObject(destination);
            var entries = output.FindProperty(path);
            int to = Find(entries, alias);
            if (to < 0 || texture.objectReferenceValue != null)
                throw new InvalidOperationException("cannot map texture reference " + name);
            // CopyFromSerializedProperty matches the entire source path,
            // including the array index. Align both at the lower index.
            // The source snapshot is never applied and the destination
            // returns to its original order before its changes are applied.
            if (to < from)
            {
                if (!inputs.MoveArrayElement(from, to))
                    throw new InvalidOperationException("cannot locate source texture " + name);
                texture = inputs.GetArrayElementAtIndex(to).FindPropertyRelative(leaf);
            }
            if (from < to && !entries.MoveArrayElement(to, from))
                throw new InvalidOperationException("cannot locate texture alias " + alias);
            output.CopyFromSerializedProperty(texture);
            if (from < to && !entries.MoveArrayElement(from, to))
                throw new InvalidOperationException("cannot restore texture alias " + alias);
            output.ApplyModifiedPropertiesWithoutUndo();
            output.Update();
            entries = output.FindProperty(path);
            if (Find(entries, alias) != to ||
                entries.GetArrayElementAtIndex(to).FindPropertyRelative(leaf).objectReferenceInstanceIDValue != id ||
                destination.GetTexture(alias) is not null)
                throw new InvalidOperationException("unverified texture reference " + alias);
        }

        internal static List<(string Array, int Index)> Unused(Material material, ShaderPropertyUsage shaders,
            VrcFallbackPropertyContract fallbacks)
        {
            var result = new List<(string, int)>();
            if (material == null || material.shader == null || material.parent != null) return result;
            var proof = shaders.Get(material.shader);
            if (proof.Uncertain != null) return result;
            using var serialized = new SerializedObject(material);
            foreach (string name in Arrays)
            {
                var array = serialized.FindProperty("m_SavedProperties." + name);
                if (array == null || !array.isArray) continue;
                for (int i = 0; i < array.arraySize; i++)
                {
                    string property = array.GetArrayElementAtIndex(i).FindPropertyRelative("first")?.stringValue;
                    if (!string.IsNullOrEmpty(property) && !proof.MayUse(property) && !fallbacks.MayUse(material, property)) result.Add((name, i));
                }
            }
            return result;
        }

        internal static Material CleanCopy(Material source, IReadOnlyList<(string Array, int Index)> unused,
            List<int> missingTextures = null)
        {
            var result = Object.Instantiate(source); result.name = source.name + " (Optimized)";
            try
            {
                using var serialized = new SerializedObject(result);
                if (missingTextures != null)
                {
                    var textures = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                    foreach (int index in missingTextures)
                        textures.GetArrayElementAtIndex(index).FindPropertyRelative("second.m_Texture")
                            .objectReferenceInstanceIDValue = 0;
                }
                foreach (var group in unused.GroupBy(p => p.Array))
                {
                    var array = serialized.FindProperty("m_SavedProperties." + group.Key);
                    foreach (int index in group.Select(p => p.Index).OrderByDescending(i => i))
                    {
                        int count = array.arraySize; array.DeleteArrayElementAtIndex(index);
                        if (array.arraySize == count) array.DeleteArrayElementAtIndex(index);
                    }
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                return result;
            }
            catch { Object.DestroyImmediate(result); throw; }
        }

        // This is a comparison projection only. Never store these copies in
        // the avatar or clear values from either source material.
        internal static bool EquivalentExcept(Material first, Material second, Func<string, bool, bool> ignored,
            Func<string, bool> canIgnoreMissing, IReadOnlyList<string> ignoredTags = null)
        {
            Material Project(Material input, SerializedObject serialized, SerializedObject peer)
            {
                var omit = new List<(string, int)>();
                List<int> missing = null;
                foreach (string group in Arrays)
                {
                    bool texture = group == "m_TexEnvs";
                    string path = "m_SavedProperties." + group;
                    var entries = serialized.FindProperty(path);
                    if (entries == null || !entries.isArray) continue;
                    var other = peer.FindProperty(path);
                    bool compare = other != null && other.isArray;
                    if (compare && SerializedProperty.DataEquals(entries, other)) continue;
                    Dictionary<string, int> positions = null;
                    // An unrelated difference (including an extra stale key)
                    // must not impose an absence proof on a shared shader input.
                    // Keep equal entries in both copies for the final comparison.
                    bool Shared(SerializedProperty entry, int index, string name)
                    {
                        if (!compare) return false;
                        if (index < other.arraySize)
                        {
                            var opposite = other.GetArrayElementAtIndex(index);
                            if (opposite.FindPropertyRelative("first")?.stringValue == name)
                                return SerializedProperty.DataEquals(entry, opposite);
                        }
                        if (positions == null)
                        {
                            positions = new Dictionary<string, int>(StringComparer.Ordinal);
                            for (int i = 0; i < other.arraySize; ++i)
                            {
                                string key = other.GetArrayElementAtIndex(i).FindPropertyRelative("first")?.stringValue;
                                if (!string.IsNullOrEmpty(key) && !positions.TryAdd(key, i)) positions[key] = -1;
                            }
                        }
                        return positions.TryGetValue(name, out int j) && j >= 0 &&
                            SerializedProperty.DataEquals(entry, other.GetArrayElementAtIndex(j));
                    }
                    for (int i = 0; i < entries.arraySize; i++)
                    {
                        var entry = entries.GetArrayElementAtIndex(i);
                        string name = entry.FindPropertyRelative("first")?.stringValue;
                        if (string.IsNullOrEmpty(name) || Shared(entry, i, name)) continue;
                        if (texture)
                        {
                            var slot = entry.FindPropertyRelative("second")?.FindPropertyRelative("m_Texture");
                            // A deleted texture and an empty slot both read as null.
                            // Project only the stale ID, preserving scale, offset
                            // and every other bit of the serialized input.
                            if (slot != null && slot.objectReferenceInstanceIDValue != 0 &&
                                slot.objectReferenceValue == null && canIgnoreMissing(name))
                            {
                                (missing ??= new List<int>()).Add(i);
                                continue;
                            }
                            // Never discard an unknown or dynamic resource.
                            if (slot == null || slot.objectReferenceInstanceIDValue != 0 &&
                                (slot.objectReferenceValue is not Texture2D image || image == null)) continue;
                        }
                        if (ignored(name, texture)) omit.Add((group, i));
                    }
                }
                return omit.Count == 0 && missing == null ? null : CleanCopy(input, omit, missing);
            }
            Material a = null, b = null;
            try
            {
                using var left = new SerializedObject(first);
                using var right = new SerializedObject(second);
                a = Project(first, left, right);
                b = Project(second, right, left);
                return (a != null || b != null) && Equivalent(a != null ? a : first, b != null ? b : second, ignoredTags);
            }
            finally
            {
                if (a != null) Object.DestroyImmediate(a);
                if (b != null) Object.DestroyImmediate(b);
            }
        }

        // GetTag can resolve inherited values or a differently cased key.
        // Compare the actual serialized overrides and never edit the map.
        // All entries outside the explicit list must match, including the
        // distinction between an absent override and a present empty one.
        private static bool SameOtherTags(SerializedProperty a, SerializedProperty b, IReadOnlyList<string> ignored)
        {
            if (a.propertyPath != "stringTagMap" || !a.isArray || !b.isArray) return false;
            SerializedProperty Next(SerializedProperty map, ref int index)
            {
                while (index < map.arraySize)
                {
                    var entry = map.GetArrayElementAtIndex(index++);
                    var key = entry.FindPropertyRelative("first");
                    if (key == null || key.propertyType != SerializedPropertyType.String ||
                        !ignored.Contains(key.stringValue, StringComparer.Ordinal)) return entry;
                }
                return null;
            }
            int i = 0, j = 0;
            while (true)
            {
                var left = Next(a, ref i);
                var right = Next(b, ref j);
                if (left == null || right == null) return left == null && right == null;
                if (!SerializedProperty.DataEquals(left, right)) return false;
            }
        }

        internal static bool Equivalent(Material first, Material second, IReadOnlyList<string> ignoredTags = null)
        {
            if (first == second) return true;
            if (first == null || second == null || first.parent != null || second.parent != null) return false;
            // All render state, keywords, tags, shader passes, texture references and
            // saved values must match exactly. Names are editor labels.
            if (ignoredTags == null || ignoredTags.Count == 0)
                return SerializedValueEquality.Matches(first, second, EditorLabels);
            return SerializedValueEquality.Matches(first, second, EditorLabels,
                (a, b) => SameOtherTags(a, b, ignoredTags));
        }
    }
}
