using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    internal sealed partial class ShaderPropertyUsage
    {
        private readonly Dictionary<(Shader, BuildTarget, bool), string> nativeDependencyIdentities = new();
        private readonly Dictionary<(ShaderData.Pass, string, BuildTarget), string> nativeArtifactIdentities = new();
        private readonly Dictionary<string, string> nativeFileDigests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> nativeImportedDependencies = new(StringComparer.Ordinal);
        private readonly Dictionary<BuildTarget, string> nativeEnvironments = new();

        internal string NativeArtifactIdentity(ShaderData.Pass pass, string compiler, BuildTarget target)
        {
            var key = (pass, compiler, target);
            if (nativeArtifactIdentities.TryGetValue(key, out string previous)) return previous;
            Shader owner = null; PassIdentifier identifier = default;
            foreach (var pair in passSnapshots)
                if (pair.Value == pass)
                {
                    owner = pair.Key.Item1;
                    identifier = new PassIdentifier((uint)pair.Key.Item2, (uint)pair.Key.Item3);
                    break;
                }
            // CompileVariant is invoked on this pass, after any UsePass alias has
            // been proved. Its importing consumer is not a compiler input. Keep
            // consumer coverage proofs separate, with their full dependencies.
            string identity = owner == null ? null : NativePreprocessIdentity(owner, owner, pass, identifier, compiler, target, false);
            nativeArtifactIdentities.Add(key, identity); return identity;
        }

        internal string NativePreprocessIdentity(Shader root, Shader owner, ShaderData.Pass pass, PassIdentifier identifier, string compiler, BuildTarget target, bool globalState = true)
        {
            if (!ContentFactCache.Enabled || compiler == null) return null;
            try
            {
                string dependencies = NativeDependencyIdentity(root, target, globalState), environment = NativeEnvironment(target);
                if (dependencies == null || environment == null) return null;
                return ContentFactCache.Shared.Key("native shader preprocessing", compiler, dependencies, environment,
                    ProgramSourceId(owner), identifier.SubshaderIndex.ToString(), identifier.PassIndex.ToString(), pass.Name,
                    ContentFactCache.TextDigest(PassSource(pass)));
            }
            catch (Exception) { return null; }
        }

        private string NativeDependencyIdentity(Shader shader, BuildTarget target, bool globalState)
        {
            var key = (shader, target, globalState);
            if (nativeDependencyIdentities.TryGetValue(key, out string previous)) return previous;
            using var cost = AnalysisCost.Measure("Native shader dependency validation");
            var programs = GetPrograms(shader);
            string identity = null;
            var proof = Get(shader);
            if (programs.Uncertain == null && programs.NativeDependenciesComplete &&
                !proof.MayExpandName("__TIME__") && !proof.MayExpandName("__DATE__") && !proof.MayExpandName("__TIMESTAMP__"))
            {
                // Include all candidate paths, even absent and inactive includes.
                // A newly installed optional package must invalidate the result.
                // Also include Unity's imported dependency graph: generated
                // passes can resolve includes relative to #line origins that
                // differ from our conservative source-discovery directories.
                var paths = new HashSet<string>(programs.NativeDependencyPaths, StringComparer.Ordinal);
                var dependencies = programs.NativeShaderDependencies.OrderBy(s => ProgramSourceId(s), StringComparer.Ordinal).ToArray();
                foreach (var dependency in dependencies)
                {
                    if (ShaderBuildSource.TryGenerated(dependency, out _, out _)) continue;
                    string asset = AssetDatabase.GetAssetPath(dependency);
                    if (string.IsNullOrEmpty(asset)) { nativeDependencyIdentities.Add(key, null); return null; }
                    if (!nativeImportedDependencies.TryGetValue(asset, out var imported))
                        nativeImportedDependencies.Add(asset, imported = AssetDatabase.GetDependencies(asset, true));
                    foreach (string item in imported)
                    {
                        string path = PhysicalPath(item);
                        if (path != null) paths.Add(path);
                    }
                }
                var parts = new List<string> { paths.Count.ToString() };
                foreach (string path in paths.OrderBy(p => p, StringComparer.Ordinal))
                {
                    parts.Add(path);
                    // Hash exact bytes, including encoding. Invalid text bytes
                    // must not alias through a lossy managed decoder.
                    if (!nativeFileDigests.TryGetValue(path, out string digest))
                    {
                        if (File.Exists(path))
                        {
                            if (nativeFileDigests.Count >= 4096 || new FileInfo(path).Length > 4 * 1024 * 1024)
                            { nativeDependencyIdentities.Add(key, null); return null; }
                            digest = ShaderAnalysisCache.Digest(File.ReadAllBytes(path));
                        }
                        nativeFileDigests.Add(path, digest);
                    }
                    parts.Add(digest);
                }
                parts.Add(dependencies.Length.ToString());
                var records = new List<(string Origin, List<string> Values)>();
                foreach (var dependency in dependencies)
                {
                    var record = new List<string>();
                    string asset = AssetDatabase.GetAssetPath(dependency);
                    if (ShaderBuildSource.TryGenerated(dependency, out string source, out string sourcePath))
                    { record.Add(sourcePath); record.Add(ContentFactCache.TextDigest(source)); }
                    else
                    {
                        if (string.IsNullOrEmpty(asset)) { nativeDependencyIdentities.Add(key, null); return null; }
                        record.Add(asset); record.Add(AssetDatabase.GetAssetDependencyHash(asset).ToString());
                    }
                    record.Add(dependency.name);
                    record.Add(dependency.keywordSpace.keywords.Length.ToString());
                    foreach (var keyword in dependency.keywordSpace.keywords.OrderBy(k => k.name, StringComparer.Ordinal))
                    {
                        record.Add(keyword.name); record.Add(keyword.isOverridable ? "global" : "local");
                        record.Add(keyword.type.ToString()); record.Add(keyword.isDynamic ? "dynamic" : "variant");
                        // Global keywords only override matching, overridable
                        // entries in this shader's imported keyword space. An
                        // unrelated shader import must not invalidate every pass.
                        // CompileVariant receives an explicit keyword set. Live
                        // global state selects coverage, not the bytes of that
                        // explicitly requested variant.
                        if (globalState && keyword.isOverridable) record.Add(Shader.IsKeywordEnabled(keyword.name) ? "enabled" : "disabled");
                    }
                    records.Add((ProgramSourceId(dependency), record));
                }
                // ProgramSourceId identifies an include directory, not a shader.
                // Distinct files in the same directory need a total ordering;
                // HashSet/Unity-object enumeration order is not persistent input.
                records.Sort((a, b) =>
                {
                    int order = string.CompareOrdinal(a.Origin, b.Origin);
                    for (int i = 0; order == 0 && i < Math.Min(a.Values.Count, b.Values.Count); i++)
                        order = string.CompareOrdinal(a.Values[i], b.Values[i]);
                    return order != 0 ? order : a.Values.Count.CompareTo(b.Values.Count);
                });
                foreach (var record in records) parts.AddRange(record.Values);
                identity = ContentFactCache.Shared.Key("native shader dependencies", parts.ToArray());
            }
            nativeDependencyIdentities.Add(key, identity); return identity;
        }

        private static readonly MethodInfo PlatformKeywords = typeof(ShaderUtil).GetMethod("GetShaderPlatformKeywordsForBuildTarget",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(ShaderCompilerPlatform), typeof(BuildTarget), typeof(GraphicsTier) }, null);
        private static readonly PropertyInfo DisableOptimization = typeof(ShaderUtil).GetProperty("disableShaderOptimization",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        internal string NativeArtifactMiss(ShaderData.Pass pass, string compiler, BuildTarget target, string variant)
        {
            foreach (var pair in passSnapshots)
            {
                if (pair.Value != pass) continue;
                var owner = pair.Key.Item1;
                string origin = AssetDatabase.GetAssetPath(owner);
                if (string.IsNullOrEmpty(origin)) origin = ProgramSourceId(owner) + "/" + owner.name;
                return CacheInputHistory.CompareAndRecord(ContentFactCache.Shared,
                    origin + "/" + pair.Key.Item2 + "/" + pair.Key.Item3 + "/" + variant,
                    new[] { "compiler", "platform defines/options", "source/import/include dependencies", "pass source" },
                    new[] { compiler, NativeEnvironment(target), NativeDependencyIdentity(owner, target, false), ContentFactCache.TextDigest(PassSource(pass)) });
            }
            return "untracked pass";
        }

        internal string NativeEnvironment(BuildTarget target)
        {
            if (nativeEnvironments.TryGetValue(target, out string previous)) return previous;
            string identity = null;
            try
            {
                // Unity's CompileVariant/PreprocessVariant wrappers obtain these
                // exact built-in defines for the requested target and tier. This
                // https://github.com/Unity-Technologies/UnityCsReference/blob/2022.3/Editor/Mono/ShaderUtil.cs
                // is the compiler input projection, not a hand-maintained list of
                // project settings. Tier changes, color space and compiler flags
                // still invalidate; application metadata and other platforms do not.
                // An unavailable API disables persistence, never shader analysis.
                var backends = ShaderMeshInputs.Backends(PlayerSettings.GetGraphicsAPIs(target));
                if (PlatformKeywords != null && DisableOptimization != null && backends != null && backends.Length != 0)
                {
                    var parts = new List<string> { Application.unityVersion, target.ToString(),
                        QualitySettings.activeColorSpace.ToString(), DisableOptimization.GetValue(null).ToString() };
                    foreach (var backend in backends)
                    foreach (var tier in ShaderMeshInputs.Tiers)
                    {
                        var defines = PlatformKeywords.Invoke(null, new object[] { backend, target, tier }) as BuiltinShaderDefine[];
                        if (defines == null) { nativeEnvironments.Add(target, null); return null; }
                        Array.Sort(defines);
                        parts.Add(backend.ToString()); parts.Add(tier.ToString());
                        parts.Add(string.Join(";", defines));
                    }
                    identity = ContentFactCache.Shared.Key("native shader environment", parts.ToArray());
                }
            }
            catch (Exception) { /* Unknown compiler environments are not persistent. */ }
            nativeEnvironments.Add(target, identity); return identity;
        }
    }
}
