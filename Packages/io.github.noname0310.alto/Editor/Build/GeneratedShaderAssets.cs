using System;
using System.Collections.Generic;
using System.IO;
using nadena.dev.ndmf.runtime;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Build
{
    // Unity's player shader cache also keys on GUID and local file ID. Random
    // sub-asset IDs defeat it even for identical code. Give only newly generated
    // SDK shaders their own main asset inside the current, disposable NDMF folder.
    // Never keep asset references across builds or change a pre-existing file.
    internal sealed class GeneratedShaderAssets : IDisposable
    {
        private List<(Shader shader, string path)> outputs;

        internal Action<Object> Wrap(Object container, OptimizationAnalysis analysis, Action<Object> save)
        {
            if (!(container is SubAssetContainer) || !ContentFactCache.Enabled ||
                EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer ||
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64) return save;

            string asset = AssetDatabase.GetAssetPath(container);
            if (string.IsNullOrEmpty(asset) || !File.Exists(asset) || !AssetDatabase.IsMainAsset(container)) return save;
            string folder = Path.GetDirectoryName(asset)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(folder) || !AssetDatabase.IsValidFolder(folder)) return save;

            return value =>
            {
                if (value is Shader shader && shader != null && !EditorUtility.IsPersistent(shader) &&
                    ShaderBuildSource.TryGenerated(shader, out string source, out _))
                {
                    try
                    {
                        // The native snapshot includes compiler, environment,
                        // keyword and include dependencies (including missing files).
                        string identity = analysis.Shaders.NativeBuildIdentity(shader, BuildTarget.StandaloneWindows64);
                        if (identity != null)
                        {
                            string guid = ContentFactCache.TextDigest("ALTO/SDK shader/1\n" + identity + "\n" + source).Substring(0, 32);
                            guid = ForOutputFolder(folder, guid);
                            if (TrySave(shader, folder, guid))
                            {
                                Track(shader);
                                return;
                            }
                        }
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        // A missing proof or unavailable asset database must not
                        // prevent the normal NDMF saver from serializing a shader.
                        if (EditorUtility.IsPersistent(shader)) throw;
                    }
                }
                save(value);
            };
        }

        internal void Track(Shader shader)
        {
            outputs ??= new List<(Shader, string)>();
            outputs.Add((shader, AssetDatabase.GetAssetPath(shader)));
        }

        // Each shader import can dirty previously imported shaders as their
        // fallback dependencies resolve. Take all stamps after the entire
        // batch is on disk. A stamp taken per import would expire immediately.
        public void Dispose()
        {
            var pending = outputs;
            outputs = null;
            if (pending == null) return;
            try
            {
                pending.RemoveAll(pair => pair.shader == null || !EditorUtility.IsDirty(pair.shader) ||
                    AssetDatabase.GetAssetPath(pair.shader) != pair.path || !AssetDatabase.IsMainAsset(pair.shader));
                if (pending.Count == 0) return;
                AssetDatabase.StartAssetEditing();
                try
                {
                    foreach (var (shader, _) in pending) AssetDatabase.SaveAssetIfDirty(shader);
                }
                finally { AssetDatabase.StopAssetEditing(); }
                foreach (var (shader, path) in pending)
                {
                    if (shader != null && EditorUtility.IsDirty(shader) && AssetDatabase.GetAssetPath(shader) == path &&
                        AssetDatabase.IsMainAsset(shader)) SaveGuard.RecordSaved(shader, path);
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Leave normal NDMF saving enabled when an import is unavailable.
                SaveGuard.Clear();
            }
        }

        // Two avatars can coexist in the temporary tree. A live shader in
        // another folder must not be borrowed: that avatar can be rebuilt or
        // deleted first. Keep a deterministic second identity for this owner.
        internal static string ForOutputFolder(string folder, string guid)
        {
            string existing = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(existing) || !existing.EndsWith("/ALTO-" + guid + ".asset", StringComparison.Ordinal) ||
                existing == folder + "/ALTO-" + guid + ".asset" || !File.Exists(existing)) return guid;
            return ContentFactCache.TextDigest("ALTO/SDK parallel output/1\n" + guid + "\n" + folder).Substring(0, 32);
        }

        // An imported Shader can be marked dirty again as Unity resolves
        // fallbacks. Rewriting it during each later SaveAssets rotates Unity's
        // shader cache even when the serialized data has not changed.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/AssetModificationProcessor.OnWillSaveAssets.html
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/EditorUtility.GetDirtyCount.html
        internal sealed class SaveGuard : AssetModificationProcessor
        {
            private sealed class Stamp : IDisposable
            {
                private readonly Shader shader;
                private readonly (Object asset, int changes)[] contents;
                private readonly DateTime written;
                private readonly long length;
                private SerializedObject beforeImport;

                public void Dispose()
                {
                    beforeImport?.Dispose();
                    beforeImport = null;
                }

                internal Stamp(Shader value, string path, FileInfo file)
                {
                    shader = value;
                    // Importers may expose hidden metadata alongside the shader.
                    // Include every entry so additions and edits fail open.
                    var objects = AssetDatabase.LoadAllAssetsAtPath(path);
                    contents = new (Object, int)[objects.Length];
                    for (int i = 0; i < objects.Length; ++i)
                        contents[i] = (objects[i], EditorUtility.GetDirtyCount(objects[i]));
                    written = file.LastWriteTimeUtc;
                    length = file.Length;
                }

                // Unity can dirty a shader while resolving fallbacks. Comparing an
                // enclosing pass or snippet with DataEquals can both disagree on
                // identical fields and rescan megabytes of source at each level.
                // Reject different root hashes early, then compare every leaf once.
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SerializedProperty-contentHash.html
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SerializedProperty.DataEquals.html
                private static bool SameShaderSnapshot(SerializedObject before, SerializedObject after)
                {
                    using var left = before.GetIterator();
                    using var right = after.GetIterator();
                    bool descend = true, program = false, compilerInput = false;
                    while (left.Next(descend))
                    {
                        if (!right.Next(descend) || left.depth != right.depth ||
                            left.propertyType != right.propertyType || left.name != right.name) return false;
                        if (left.depth == 0)
                        {
                            if (left.contentHash != right.contentHash) return false;
                            program |= left.name == "m_ParsedForm";
                            compilerInput |= left.name == "m_CompileInfo";
                        }
                        descend = left.propertyType == SerializedPropertyType.Generic && left.hasChildren;
                        if (descend)
                        {
                            if (!right.hasChildren || left.type != right.type) return false;
                        }
                        else if (!SerializedProperty.DataEquals(left, right)) return false;
                    }
                    return program && compilerInput && !right.Next(false);
                }

                internal bool Matches(string path, bool siblingWillImport)
                {
                    if (shader == null || AssetDatabase.GetAssetPath(shader) != path) return false;
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length != length || file.LastWriteTimeUtc != written) return false;
                    // Never hide edits to a different asset at the same path
                    // or to a sub-asset another extension has attached.
                    Object[] assets = AssetDatabase.LoadAllAssetsAtPath(path);
                    if (assets.Length != contents.Length) return false;
                    bool found = false;
                    for (int i = 0; i < assets.Length; ++i)
                    {
                        Object current = assets[i];
                        if (current == null || current != contents[i].asset) return false;
                        int changes = EditorUtility.GetDirtyCount(current);
                        if (changes != contents[i].changes)
                        {
                            if (current != shader || beforeImport == null) return false;
                            using var now = new SerializedObject(shader);
                            if (!SameShaderSnapshot(beforeImport, now)) return false;
                            contents[i] = (current, changes);
                        }
                        found |= current == shader;
                    }
                    // Saving a previous output can dirty every other shader as Unity
                    // resolves its dependencies. Keep an independent snapshot only
                    // for the affected save round, and only for the shader itself.
                    // Hidden importer metadata and other sub-assets stay on the strict path.
                    // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SerializedObject.Update.html
                    if (!siblingWillImport) Dispose();
                    else if (found) beforeImport ??= new SerializedObject(shader);
                    return found;
                }
            }

            private static readonly Dictionary<string, Stamp> Pending = new(StringComparer.Ordinal);

            internal static void RecordSaved(Shader shader, string path)
            {
                var file = new FileInfo(path);
                if (!file.Exists) return;
                if (Pending.Count == 0)
                {
                    EditorApplication.delayCall -= Clear;
                    EditorApplication.delayCall += Clear;
                }
                if (Pending.TryGetValue(path, out var previous)) previous.Dispose();
                Pending[path] = new Stamp(shader, path, file);
            }

            internal static void Clear()
            {
                foreach (var stamp in Pending.Values) stamp.Dispose();
                Pending.Clear();
                EditorApplication.delayCall -= Clear;
            }

            private static HashSet<string> OtherOutputFolders(string[] paths)
            {
                HashSet<string> folders = null;
                foreach (string path in paths)
                {
                    if (path == null || !path.Contains("/ALTO-") || !path.EndsWith(".asset", StringComparison.Ordinal) ||
                        Pending.ContainsKey(path)) continue;
                    string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (!string.IsNullOrEmpty(guid) && path.EndsWith("/ALTO-" + guid + ".asset", StringComparison.Ordinal) &&
                        AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(Shader))
                        (folders ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(Path.GetDirectoryName(path));
                }
                return folders;
            }

            internal static string[] OnWillSaveAssets(string[] paths)
            {
                if (Pending.Count == 0) return paths;
                HashSet<string> otherFolders;
                try { otherFolders = OtherOutputFolders(paths); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { Clear(); return paths; }
                List<string> retained = null;
                for (int i = 0; i < paths.Length; ++i)
                {
                    string path = paths[i];
                    if (path != null && Pending.TryGetValue(path, out var stamp))
                    {
                        bool skip = false;
                        try
                        {
                            // A clean member of this same output batch can also be in
                            // the save list. It does not qualify as a previous build.
                            bool siblingWillImport = otherFolders != null &&
                                (otherFolders.Count > 1 || !otherFolders.Contains(Path.GetDirectoryName(path)));
                            skip = stamp.Matches(path, siblingWillImport);
                        }
                        catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* Allow the save. */ }
                        if (skip)
                        {
                            if (retained == null)
                            {
                                retained = new List<string>(paths.Length);
                                for (int j = 0; j < i; ++j) retained.Add(paths[j]);
                            }
                            continue;
                        }
                        stamp.Dispose();
                        Pending.Remove(path);
                    }
                    retained?.Add(path);
                }
                return retained?.ToArray() ?? paths;
            }
        }

        internal static bool TrySave(Shader shader, string folder, string guid)
        {
            string path = folder + "/ALTO-" + guid + ".asset";
            string existing = AssetDatabase.GUIDToAssetPath(guid);
            // GUIDToAssetPath may still report a deleted asset in this session.
            if (File.Exists(path) || File.Exists(path + ".meta") ||
                (!string.IsNullOrEmpty(existing) && (File.Exists(existing) || File.Exists(existing + ".meta") ||
                    !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(existing, AssetPathToGUIDOptions.OnlyExistingAssets))))) return false;

            // CreateAsset on a new path ignores an orphan .meta. Import an empty
            // native asset first, then replace only that placeholder so all live
            // material references still point to the original Shader instance.
            bool wroteMeta = false, wroteAsset = false;
            try
            {
                using (var stream = new FileStream(path + ".meta", FileMode.CreateNew, FileAccess.Write))
                {
                    wroteMeta = true;
                    using var meta = new StreamWriter(stream);
                    meta.Write("fileFormatVersion: 2\nguid: " + guid + "\n");
                }
                var placeholder = ScriptableObject.CreateInstance<SubAssetContainer>();
                placeholder.name = Path.GetFileNameWithoutExtension(path);
                try
                {
                    InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { placeholder }, path, false);
                    wroteAsset = true;
                }
                finally { Object.DestroyImmediate(placeholder); }
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                if (AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != guid ||
                    !(AssetDatabase.LoadMainAssetAtPath(path) is SubAssetContainer)) return false;
                AssetDatabase.CreateAsset(shader, path);
                return EditorUtility.IsPersistent(shader);
            }
            finally
            {
                if (!EditorUtility.IsPersistent(shader))
                {
                    if (wroteAsset && AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) == guid)
                        AssetDatabase.DeleteAsset(path);
                    else
                    {
                        if (wroteAsset && File.Exists(path)) File.Delete(path);
                        if (wroteMeta && File.Exists(path + ".meta")) File.Delete(path + ".meta");
                    }
                }
            }
        }
    }
}
