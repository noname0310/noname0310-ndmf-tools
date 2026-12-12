using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // Discover a finite input-use slice, then cover its preprocessing choices.
    // Intermediate representatives are discovery probes, never absence proofs.
    // Success requires a fixed point: every projected choice was compiled and
    // proved, and none of those programs introduces a new input-use dependency.
    internal static class ShaderInputVariantProof
    {
        internal const int MaximumRounds = 32;
        internal sealed class Sample : IDisposable
        {
            internal string Original, Specialized, SourceId, Issue;
            internal bool InputLive, HitLimit;
            internal ShaderInputPreparation Preparation;
            public void Dispose() => Preparation?.Dispose();
        }
        internal sealed class Result
        {
            internal bool Complete, InputLive, HitLimit;
            internal string Issue;
            internal int Samples;
            internal readonly HashSet<string> Names = new(StringComparer.Ordinal);
            internal Result Incomplete(string issue, bool hitLimit = false)
            {
                Issue = issue;
                HitLimit = hitLimit;
                return this;
            }
        }

        internal static Result Analyze(ShaderInputQuery query, string entry,
            Func<string[], Sample> sample, Func<ShaderInputDemand, ShaderPreprocessorGraph> dependencies,
            Func<ShaderPreprocessorGraph, Func<string, bool>, ShaderKeywordPlan> plan,
            Func<string, string, ShaderType, (D3DShaderInputs.Input[] Inputs, string Error)> compile,
            Func<Sample, ShaderInputUseSlice> analyzeSlice = null,
            Func<IReadOnlyList<string[]>, IDisposable> prefetch = null,
            Func<ShaderPreprocessorGraph, string> validateDependencies = null)
        {
            var result = new Result();
            var demand = new ShaderInputDemand(query);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var choices = plan(null, _ => true);
            for (int round = 0; round < MaximumRounds; round++)
            {
                if (choices.Issue != null) return result.Incomplete(choices.Issue, choices.HitLimit);
                List<string[]> unvisited = null;
                if (prefetch != null)
                {
                    unvisited = new List<string[]>();
                    foreach (var keywords in choices.Variants)
                        if (!visited.Contains(string.Join(";", keywords))) unvisited.Add(keywords);
                }
                using var batch = unvisited?.Count > 1 ? prefetch(unvisited) : null;
                foreach (var keywords in choices.Variants)
                {
                    if (!visited.Add(string.Join(";", keywords))) continue;
                    if (++result.Samples > ShaderMeshInputs.MaximumVariantsPerUnit)
                        return result.Incomplete("Input-query representative limit reached", true);
                    using var value = sample(keywords);
                    if (value.InputLive) { result.InputLive = true; return result; }
                    if (value.Issue != null) return result.Incomplete(value.Issue, value.HitLimit);
                    var slice = analyzeSlice == null ? Slice(value, query, entry, compile) : analyzeSlice(value);
                    if (!slice.Complete || !slice.LocationsComplete)
                        return result.Incomplete(slice.Issue ?? "Input-use source locations are incomplete");
                    demand.Include(slice);
                }
                var graph = dependencies(demand);
                if (graph.Issue != null) return result.Incomplete(graph.Issue, graph.HitLimit);
                string dependencyIssue = validateDependencies?.Invoke(graph);
                if (dependencyIssue != null) return result.Incomplete(dependencyIssue);
                choices = plan(graph, keyword => !graph.CodeDependencies.Contains(keyword));
                if (choices.Issue != null) return result.Incomplete(choices.Issue, choices.HitLimit);
                if (choices.Variants.All(v => visited.Contains(string.Join(";", v))))
                { result.Names.UnionWith(demand.Names); result.Complete = true; return result; }
            }
            return result.Incomplete("Input-use dependency fixed point did not converge", true);
        }

        internal static ShaderInputUseSlice Slice(Sample value, ShaderInputQuery query, string entry,
            Func<string, string, ShaderType, (D3DShaderInputs.Input[] Inputs, string Error)> compile)
        {
            (ShaderInputProgram, ShaderInputProgram) programs;
            using (AnalysisCost.Measure("Shader slice structural parse"))
                programs = value.Preparation == null
                    ? (new ShaderInputProgram(value.Original, value.SourceId ?? ""), new ShaderInputProgram(value.Specialized))
                    : value.Preparation.Get(value.Original, value.Specialized);
            var original = programs.Item1; var specialized = programs.Item2;
            using var cost = AnalysisCost.Measure("Shader slice dataflow");
            var slice = new ShaderInputUseSlice(value.Specialized, original, query, entry, specialized.ScalarConstants, compile);
            if (specialized.Issue != null) { slice.Complete = false; slice.Issue = specialized.Issue; }
            return slice;
        }
    }
}
