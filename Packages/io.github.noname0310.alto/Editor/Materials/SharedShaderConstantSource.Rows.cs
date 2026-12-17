using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.BlendShapeOptimization;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    // Validate the generated material routing code against every covered
    // stage and variant using the same layout contract as constant folding.
    internal static partial class SharedShaderConstantSource
    {
        private static bool BuiltinStereo(LocalKeyword key) =>
            key.type == ShaderKeywordType.BuiltinDefault && IsStereoKeyword(key.name);

        internal static bool IsStereoKeyword(string name) => name == "STEREO_INSTANCING_ON" ||
            name == "STEREO_MULTIVIEW_ON" || name == "STEREO_CUBEMAP_RENDER_ON" || name == "UNITY_SINGLE_PASS_STEREO";

        // Unity 2022.3 D3D11 can submit both single-pass and instanced
        // stereo to IPreprocessShaders. Validate that pair as well, even
        // when the installed SDK subsequently strips the duplicate.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/shader-keywords.html
        internal static string[][] StereoAlternatives(string[] stereo)
        {
            var rows = new List<string[]>(stereo.Length + 2) { Array.Empty<string>() };
            foreach (var key in stereo) rows.Add(new[] { key });
            if (Array.IndexOf(stereo, "STEREO_INSTANCING_ON") >= 0 && Array.IndexOf(stereo, "UNITY_SINGLE_PASS_STEREO") >= 0)
                rows.Add(new[] { "STEREO_INSTANCING_ON", "UNITY_SINGLE_PASS_STEREO" });
            return rows.ToArray();
        }

        private static string[][] DrawVariants(Shader generated, ShaderData.Pass pass, int subshader, int index,
            ShaderType stage, ref NativeShaderVariants native, PassType? type, AvatarShaderVariants excluded)
        {
            // The generated program contains only explicit passes, including
            // resolved imports. Its snippet indices are now well-defined.
            var keys = ShaderUtil.GetPassKeywords(generated, new PassIdentifier((uint)subshader, (uint)index),
                stage, ShaderCompilerPlatform.D3D);
            var stereo = keys.Where(BuiltinStereo).Select(k => k.name).Distinct(StringComparer.Ordinal).ToArray();
            var local = keys.Where(k => !BuiltinStereo(k) && !excluded.Excludes(k)).ToArray();
            var modes = StereoAlternatives(stereo);
            int limit = MaximumVariants / modes.Length;
            var combinations = ShaderKeywordPlan.Create(pass.SourceCode, stage, local, null, false, limit,
                backend: ShaderCompilerPlatform.D3D);
            var variants = combinations.Variants;
            // Project after applying the build scope even when the smaller
            // source product now fits. Mutually exclusive light types in an
            // engine shortcut must not become five independent switches.
            if (combinations.Issue != null || variants.Length > 32 || local.Length < keys.Length - stereo.Length)
            {
                // Project the complete repeated-pass family, never a single
                // pass chosen by its position in the collection.
                try
                {
                    var projected = (native ??= NativeShaderVariants.Read(generated, MaximumVariants))
                        .Project(type, local.Select(keyword => keyword.name), limit);
                    if (combinations.Issue != null || projected.Length < variants.Length) variants = projected;
                }
                catch (InvalidOperationException) when (combinations.Issue == null)
                {
                    // The independently bounded source product is still safe.
                }
            }
            if (variants == null || variants.Length == 0)
                throw new InvalidOperationException("missing generated keyword coverage");
            if (stereo.Length == 0) return variants;
            return variants.SelectMany(row => modes.Select(mode => mode.Length == 0
                ? row : row.Concat(mode).OrderBy(n => n, StringComparer.Ordinal).ToArray())).ToArray();
        }

        // Unity emits one tier when every tier setting is identical.
        // Explicit tier directives or injected tier keywords retain the
        // complete sweep even when the editor defaults currently agree.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/graphics-tiers.html
        private static GraphicsTier[] DrawTiers(Shader shader, Shader original, ShaderPropertyUsage sources,
            BuildTarget target, string source)
        {
            var tiers = ShaderMeshInputs.Tiers;
            if (source.Contains("hardware_tier_variants") ||
                shader.keywordSpace.keywords.Any(k => k.name.StartsWith("UNITY_HARDWARE_TIER", StringComparison.Ordinal)))
                return tiers;
            // Tier settings can differ in CPU-only fields. For programs
            // independent of the tier identifier, compare the actual compiler
            // inputs Unity uses for CompileVariant and PreprocessVariant.
            // https://github.com/Unity-Technologies/UnityCsReference/blob/2022.3/Editor/Mono/ShaderUtil.cs
            var proof = sources.Get(original);
            var programs = sources.GetPrograms(original);
            if (programs.Uncertain != null || !programs.NativeDependenciesComplete || proof.UnknownTokens ||
                proof.MayExpandName("hardware_tier_variants") ||
                Enumerable.Range(1, 3).Any(i => proof.MayExpandName("UNITY_HARDWARE_TIER" + i))) return tiers;
            // A missing literal include cannot cause a tier-specific
            // expansion by itself. With no tier selector in the preceding
            // tokens, every equivalent tier reaches that include together
            // and native preprocessing must succeed before we publish.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var distinct = new List<GraphicsTier>();
            foreach (var tier in tiers)
            {
                var flags = ShaderUtil.GetShaderPlatformKeywordsForBuildTarget(ShaderCompilerPlatform.D3D, target, tier);
                if (flags == null) return tiers;
                if (seen.Add(string.Join(",", flags.OrderBy(f => f)))) distinct.Add(tier);
            }
            return distinct.ToArray();
        }

        private const string RowValidationKind = AnalysisCacheContracts.MaterialRowValidation;

        // Record a complete validation, never a partial sweep, a failed
        // compile, or a Shader object. Import and check the layout again
        // even on a hit. A new optional include or a change in Unity's
        // per-pass keyword inventory must invalidate a linked program.
        private static string RowValidationKey(Shader original, ShaderData after, ValidationPlan plan,
            ShaderPropertyUsage sources, string source, BuildTarget target, MaterialRowShader.LinkedProof proof)
        {
            var identity = sources.NativeBuildIdentity(original, target);
            if (identity == null) return null;
            var parts = new List<string> { identity, ContentFactCache.TextDigest(source), proof != null ? "linked" : "direct",
                string.Join(",", plan.Tiers), proof?.ValidationContext };
            if (!string.IsNullOrEmpty(proof?.ResourceRestrictions))
                parts.Add("row inputs " + proof.ResourceRestrictions);
            foreach (var unit in plan.Stages)
            {
                if (unit.Keywords == null) continue;
                parts.Add(unit.Subshader + "/" + unit.Pass + "/" + unit.Stage);
                var pass = after.GetSerializedSubshader(unit.Subshader).GetPass(unit.Pass);
                if (string.IsNullOrEmpty(pass.SourceCode)) return null;
                parts.Add(ContentFactCache.TextDigest(pass.SourceCode));
                parts.Add(string.Join(";", unit.Keywords.Select(row => string.Join(",", row))));
            }
            plan.OriginalIdentity = identity;
            plan.GeneratedSource = source;
            return ContentFactCache.Shared.Key(RowValidationKind, parts.ToArray());
        }

        // The routing transform has a different proof than numeric folding,
        // but uses the same complete keyword and stage inventory. Compiling
        // the current Editor variant alone can miss a client-side failure.
        internal static Shader ImportRows(Shader original, string source, ShaderPropertyUsage sources, BuildTarget target,
            MaterialRowShader.LinkedProof proof = null, AvatarShaderVariants scope = default,
            Func<ISet<string>, bool> preferDefaults = null)
        {
            if (!SupportedTarget(target) || VrcFallbackPropertyContract.ExactName(original))
                throw new InvalidOperationException("unsupported shader replacement target");
            Shader result = null;
            try
            {
                result = Import(original, source, null);
                if (result == null || ShaderUtil.ShaderHasError(result))
                    throw new InvalidOperationException("generated row shader did not import");
                var plan = Preflight(original, sources, null, result, source, target, scope);
                var after = ValidateLayout(plan, result);
                var key = RowValidationKey(original, after, plan, sources, source, target, proof);
                if (MaterialTextureBudget.PreferCachedDefaults(ContentFactCache.Shared, key, preferDefaults)) return null;
                if (!ContentFactCache.Shared.TryRead(RowValidationKind, key, r => r.ReadBoolean(), out bool valid) || !valid)
                {
                    var certificates = ValidateRows(plan, after, target, proof, key, preferDefaults);
                    if (certificates == null) return null;
                    if (ShaderUtil.ShaderHasError(result)) throw new InvalidOperationException("generated row variant failed");
                    foreach (var certificate in certificates) certificate?.Commit();
                    ContentFactCache.Shared.Store(RowValidationKind, key, w => w.Write(true));
                }
                ShaderBuildSource.Register(result, source, ShaderBuildSource.PhysicalPath(original), Array.Empty<string>());
                var complete = result; result = null; return complete;
            }
            finally { if (result != null) UnityEngine.Object.DestroyImmediate(result); }
        }

        private static IEnumerable<MaterialStageValidation> ValidateRows(ValidationPlan plan, ShaderData after, BuildTarget target,
            MaterialRowShader.LinkedProof proof, string programKey, Func<ISet<string>, bool> preferDefaults)
        {
            // Check one program per pass and stage before sweeping all
            // variants so an unsuitable shadow or additional pass fails early.
            // Forward lighting and shadow combinations can exceed the
            // fragment sampler limit even when the first variant compiled.
            // Check those stages first. Coverage and cache keys stay identical.
            var stages = plan.Stages.OrderByDescending(stage => stage.Stage == ShaderType.Fragment).ToArray();
            var textures = new MaterialTextureBudget(ContentFactCache.Shared, programKey);
            int width = D3DVariantChecks.WorkerLimit(Environment.ProcessorCount, SystemInfo.systemMemorySize);
            // The first-variant probe and the full sweep are part of the
            // same pass/stage proof. Share only confirmed D3D layouts and
            // keep every Unity fallback and texture budget check intact.
            var confirmed = new Dictionary<(int, int, ShaderType), HashSet<(GraphicsTier, string)>>();
            var certificates = new Dictionary<(int, int, ShaderType), MaterialStageValidation>();
            int[] programLines = null;
            string layout = programKey == null ? null : MaterialStageValidation.SharedLayout(plan.GeneratedSource, out programLines);
            // Only project line offsets when the authored program order maps
            // one-to-one to the serialized passes. Other layouts still have
            // the existing complete-program cache.
            if (programLines == null || plan.PassCounts.Sum() != programLines.Length) layout = null;
            for (int sweep = 0; sweep < 2; sweep++)
            foreach (var stage in stages)
            {
                if (sweep == 1 && preferDefaults != null)
                {
                    // All first-variant probes, including replayed ones, are in.
                    // A requested replan must not publish a validation result.
                    if (textures.PreferObservedDefaults(programKey, preferDefaults)) return null;
                    preferDefaults = null;
                }
                if (stage.Keywords == null) continue;
                var pass = after.GetSerializedSubshader(stage.Subshader).GetPass(stage.Pass);
                var unit = (stage.Subshader, stage.Pass, stage.Stage);
                MaterialStageValidation certificate = null;
                if (layout != null && !certificates.TryGetValue(unit, out certificate))
                {
                    var cache = ContentFactCache.Shared;
                    int index = stage.Pass;
                    for (int sub = 0; sub < stage.Subshader; sub++) index += plan.PassCounts[sub];
                    string identity = MaterialStageValidation.Key(cache, plan.OriginalIdentity, proof?.ValidationContext,
                        stage.Subshader, stage.Pass, stage.Stage, target, stage.Original.SourceCode, pass.SourceCode,
                        layout + "/" + programLines[index], proof?.Entry(stage.Pass, "vertex"), proof?.Entry(stage.Pass, "fragment"),
                        stage.Keywords, plan.Tiers);
                    certificate = MaterialStageValidation.Open(cache, identity, plan.Tiers);
                    certificates.Add(unit, certificate);
                }
                if (certificate?.Cached == true)
                {
                    certificate.Replay(textures, stage.Subshader, stage.Pass, stage.Stage, sweep == 0, proof);
                    continue;
                }
                string entry = proof?.Entry(stage.Pass, stage.Stage == ShaderType.Vertex ? "vertex" : "fragment");
                // Unity preprocesses both sides of every linked variant. The
                // worker compiler checks the entire generated program. Ask
                // Unity to compile every new interface and any unresolved
                // case. Direct programs retain the full Unity sweep.
                void Verify(string[] flags, GraphicsTier level) =>
                    textures.Observe(stage.Subshader, stage.Pass, level, stage.Stage,
                        Compile(plan, pass, stage.Stage, flags, target, level, false, null), certificate, sweep == 0);
                if (!confirmed.TryGetValue(unit, out var layouts)) confirmed.Add(unit, layouts = new());
                using var originals = proof != null && sweep == 1 && plan.OriginalIdentity != null && stage.Keywords.Length >= 16
                    ? new ShaderVariantSources(ContentFactCache.Shared, plan.OriginalIdentity, stage.Subshader,
                        stage.Pass, stage.Stage, target, stage.Keywords, plan.Tiers)
                    : null;
                using var checks = entry == null || stage.Stage != ShaderType.Vertex && stage.Stage != ShaderType.Fragment
                    ? null : new D3DVariantChecks(Verify, code => D3DVariantLayout.Compile(code, entry, stage.Stage), width, layouts);
                for (int i = 0; i < stage.Keywords.Length; i++)
                for (int t = 0; t < plan.Tiers.Length; t++)
                {
                    if ((i == 0 && t == 0) != (sweep == 0)) continue;
                    var keywords = stage.Keywords[i];
                    var tier = plan.Tiers[t];
                    if (proof != null)
                    {
                        string original = originals?.Read(i, t);
                        if (original == null)
                        {
                            var before = stage.Original.PreprocessVariant(stage.Stage, keywords, ShaderCompilerPlatform.D3D, target, tier, false);
                            if (!before.Success || string.IsNullOrWhiteSpace(before.PreprocessedCode))
                                throw new InvalidOperationException("unavailable preprocessed shader variant");
                            original = before.PreprocessedCode;
                            originals?.Record(i, t, original);
                        }
                        var current = pass.PreprocessVariant(stage.Stage, keywords, ShaderCompilerPlatform.D3D, target, tier, false);
                        if (!current.Success || string.IsNullOrWhiteSpace(current.PreprocessedCode))
                            throw new InvalidOperationException("unavailable preprocessed shader variant");
                        string generated = current.PreprocessedCode;
                        if (checks != null)
                        {
                            int passIndex = stage.Pass;
                            checks.Enqueue(generated, keywords, tier, code => proof.Validate(original, code, passIndex, certificate));
                            continue;
                        }
                        proof.Validate(original, generated, stage.Pass, certificate);
                    }
                    Verify(keywords, tier);
                }
                checks?.Finish();
            }
            proof?.Complete();
            return certificates.Values;
        }
    }
}
