using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Analysis
{
    internal sealed partial class ShaderMeshInputs
    {
        private const string CoverageKind = "complete shader input coverage";
        // Differential validation can exercise the lower-level artifact caches.
        internal static bool CacheCompleteCoverage = true;
        internal static bool CacheCompletedUnits = true;
        internal int CoverageCacheHits { get; private set; }
        internal int RetainedInputCacheHits { get; private set; }
        internal int AnalysisLimitCacheHits { get; private set; }
        private const string RetainedInputKind = "retained shader input inspection";
        private const string LimitKind = "shader input analysis limit";
        private const string UnitCoverageKind = "completed shader unit coverage";
        private static readonly string LimitBudget = FormattableString.Invariant(
            $"variants={MaximumVariantsPerUnit}/rounds={ShaderInputVariantProof.MaximumRounds}/preprocessor={PpBudget.Signature}");

        internal enum InspectionOutcome { TransientFailure, ProvenUnused, PossiblyUsed, AnalysisLimit }

        internal static InspectionOutcome Classify(string issue, bool hitLimit)
        {
            if (issue == null) return InspectionOutcome.ProvenUnused;
            if (issue == IndexIssue) return InspectionOutcome.PossiblyUsed;
            return hitLimit ? InspectionOutcome.AnalysisLimit : InspectionOutcome.TransientFailure;
        }

        private string InspectCached(Shader shader, BuildTarget target, ShaderInputQuery query, string signature,
            IReadOnlyDictionary<string, float> constants, Material material, out HashSet<string> observed,
            HashSet<ShaderData.Pass> disabled = null)
        {
            observed = null;
            string coverage = CoverageKey(shader, target, query, signature);
            if (coverage == null) return Inspect(shader, target, query, constants, material, out observed, out _, disabled);
            if (HasCoverage(coverage)) return null;
            if (HasRetainedInput(coverage)) return IndexIssue;
            var cache = ContentFactCache.Shared;
            string limitKey = cache.Key(LimitKind, coverage, LimitBudget);
            if (cache.TryRead(LimitKind, limitKey, reader => reader.ReadString(), out string reason) &&
                !string.IsNullOrEmpty(reason) && reason != IndexIssue)
            {
                AnalysisLimitCacheHits++;
                AnalysisCost.Count("Shader coverage cache/analysis limit hit");
                return reason;
            }

            string issue = Inspect(shader, target, query, constants, material, out observed, out bool hitLimit, disabled);
            switch (Classify(issue, hitLimit))
            {
                case InspectionOutcome.ProvenUnused:
                    cache.Store(CoverageKind, coverage, writer => writer.Write(true));
                    break;
                case InspectionOutcome.PossiblyUsed:
                    cache.Store(RetainedInputKind, cache.Key(RetainedInputKind, coverage), writer => writer.Write(true));
                    break;
                case InspectionOutcome.AnalysisLimit:
                    // A limit only explains why this exact inspection kept the
                    // input. It must never become a unit or subset certificate.
                    cache.Store(LimitKind, limitKey, writer => writer.Write(issue));
                    AnalysisCost.Count("Shader coverage cache/analysis limit");
                    break;
                case InspectionOutcome.TransientFailure:
                    // Snapshot-local memoization ends at the next invalidation.
                    AnalysisCost.Count("Shader coverage cache/retry next snapshot");
                    break;
            }
            return issue;
        }

        // This certificate includes the completed keyword fixed point, not just
        // one compiled representative. Revalidate source/import/include/settings
        // identities and the caller's freshly proved constant set before reuse.
        // Limits use this full identity and a separate budget-dependent key.
        private string CoverageKey(Shader shader, BuildTarget target, ShaderInputQuery query, string inputs)
        {
            if (!ContentFactCache.Enabled || !CacheCompleteCoverage) return null;
            using var cost = AnalysisCost.Measure("Shader coverage cache/key validation");
            try
            {
                string identity = sources.NativeBuildIdentity(shader, target);
                return identity == null ? null : ContentFactCache.Shared.Key(CoverageKind, identity, query.Signature, inputs);
            }
            catch (Exception) { return null; }
        }

        private bool HasCoverage(string key)
        {
            using var cost = AnalysisCost.Measure("Shader coverage cache/lookup");
            if (!ContentFactCache.Shared.TryRead(CoverageKind, key, reader => reader.ReadBoolean(), out bool complete) || !complete) return false;
            CoverageCacheHits++;
            return true;
        }

        // A successfully inspected possible read is also reusable for the exact
        // program, variant universe and complete constant premise set. It never
        // authorizes removal or represents an incomplete inspection.
        private bool HasRetainedInput(string coverage)
        {
            if (coverage == null) return false;
            var cache = ContentFactCache.Shared;
            string key = cache.Key(RetainedInputKind, coverage);
            if (!cache.TryRead(RetainedInputKind, key, reader => reader.ReadBoolean(), out bool retained) || !retained) return false;
            RetainedInputCacheHits++; return true;
        }

        // One complete pass/stage/tier keyword proof remains useful when a later
        // unit is live or unsupported. Only its actually observed constant
        // premises belong in the certificate; the exact source/environment and
        // keyword universe belong in the key. Never persist a partial proof.
        private string UnitCoverageKey(InspectionUnit unit, BuildTarget target, ShaderInputQuery query, string keywords)
        {
            if (!CacheCompletedUnits || !ContentFactCache.Enabled ||
                !preprocessingIdentities.TryGetValue((unit.Pass, target), out string identity) || identity == null) return null;
            return ContentFactCache.Shared.Key(UnitCoverageKind, identity, unit.Stage.ToString(), unit.Backend.ToString(),
                unit.Tier.ToString(), target.ToString(), query.Signature, keywords);
        }

        // Read coverage once, before any speculative preprocessing. The queue
        // carries the evidence so the consumer can still visit units in order.
        private readonly struct PendingUnit
        {
            internal readonly InspectionUnit Unit;
            internal readonly string Key;
            internal readonly List<Dictionary<string, int>> Certificates;
            internal readonly Dictionary<string, int> Match;

            internal PendingUnit(InspectionUnit unit, string key, List<Dictionary<string, int>> certificates,
                IReadOnlyDictionary<string, float> constants)
            {
                Unit = unit; Key = key; Certificates = certificates; Match = null;
                foreach (var certificate in certificates)
                {
                    bool matches = true;
                    foreach (var pair in certificate)
                    {
                        if (constants != null && constants.TryGetValue(pair.Key, out float value) &&
                            FloatBits(value) == pair.Value) continue;
                        matches = false;
                        break;
                    }
                    if (!matches) continue;
                    Match = certificate;
                    break;
                }
            }
        }

        private PendingUnit ReadUnit(Shader shader, InspectionUnit unit, BuildTarget target, ShaderInputQuery query,
            string keywords, IReadOnlyDictionary<string, float> constants)
        {
            var identity = (shader, unit.Pass, unit.Stage, unit.Backend, unit.Tier, target, query.Signature, keywords);
            string key = UnitCoverageKey(unit, target, query, keywords);
            if (!unitCertificates.TryGetValue(identity, out var certificates))
            {
                if (!ContentFactCache.Shared.TryRead(UnitCoverageKind, key, ReadUnitCoverage, out certificates))
                    certificates = new();
                unitCertificates.Add(identity, certificates);
            }
            return new PendingUnit(unit, key, certificates, constants);
        }

        private static List<Dictionary<string, int>> ReadUnitCoverage(BinaryReader reader)
        {
            int count = ContentFactCache.Count(reader, 32);
            var certificates = new List<Dictionary<string, int>>(count);
            for (int i = 0; i < count; i++)
            {
                int names = ContentFactCache.Count(reader, 32768);
                var certificate = new Dictionary<string, int>(names, StringComparer.Ordinal);
                for (int j = 0; j < names; j++) certificate.Add(reader.ReadString(), reader.ReadInt32());
                certificates.Add(certificate);
            }
            return certificates;
        }

        private static void StoreUnitCoverage(string key, List<Dictionary<string, int>> certificates)
        {
            ContentFactCache.Shared.Store(UnitCoverageKind, key, writer =>
            {
                // Bound alternate value domains without limiting analysis. An
                // evicted domain is simply proved again on a later request.
                int start = Math.Max(0, certificates.Count - 32);
                writer.Write(certificates.Count - start);
                for (int i = start; i < certificates.Count; i++)
                {
                    writer.Write(certificates[i].Count);
                    foreach (var pair in certificates[i]) { writer.Write(pair.Key); writer.Write(pair.Value); }
                }
            });
        }
    }
}
