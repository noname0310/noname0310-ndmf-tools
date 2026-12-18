using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // Combined-stage preprocessing is only a discovery sample. Inspect every
    // entry interface, then require a fixed point over its source dependencies.
    // No arithmetic/DCE proof is transferred between graphics APIs.
    internal static class ShaderPassInputInterface
    {
        private static readonly HashSet<string> Qualifiers = new(new[]
        { "linear", "centroid", "nointerpolation", "noperspective", "sample", "precise", "row_major", "column_major", "snorm", "unorm" }, StringComparer.Ordinal);
        private static readonly string[] AdditionalNumericTypes = { "dword", "min16float", "min10float", "min16int", "min12int", "min16uint" };

        internal static ShaderInputUseSlice Analyze(string source, string sourceId,
            IReadOnlyDictionary<ShaderType, string> entries, ShaderInputQuery query)
        {
            var slice = new ShaderInputUseSlice();
            try
            {
                if (query.UniformQuery || query.Semantics.Length == 0 || string.IsNullOrWhiteSpace(source) || source.IndexOf('\0') >= 0)
                    throw new PpException("Combined shader input interface is not inspectable");
                if (entries.Count == 0 || !entries.ContainsKey(ShaderType.Vertex) ||
                    entries.Any(e => e.Key != ShaderType.Vertex && e.Key != ShaderType.Fragment || string.IsNullOrEmpty(e.Value)))
                    throw new PpException("Combined shader stage coverage is incomplete");

                var program = new ShaderInputProgram(source, sourceId, analyzeInitializers: false);
                if (program.Issue != null) throw new PpException(program.Issue);
                if (program.GlobalIdentifiers.Any(query.MayDeclareToken)) throw new PpException("Unverified global shader input declaration");
                // Track the named type graph, including currently unused input
                // carriers. An edge can appear only by emitting its type name;
                // a new carrier can appear only by emitting a queried semantic
                // or another carrier. Both are observed by the preprocessor.
                // Repeat after each representative to cover newly discovered
                // carriers without depending on native ShaderLab line offsets.
                var carriers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var type in program.Structs)
                    for (int i = type.Value.Begin; i < type.Value.End; i++)
                        if (query.MayDeclareToken(program.At(i))) { carriers.Add(type.Key); break; }
                bool changed;
                do
                {
                    changed = false;
                    foreach (var type in program.Structs)
                        if (program.ContainsAny(type.Value.Begin, type.Value.End, carriers)) changed |= carriers.Add(type.Key);
                    // An alias or other global declaration can connect a carrier
                    // to a differently named type. Retain its complete global
                    // identifier set rather than guessing a typedef grammar.
                    if (program.GlobalIdentifiers.Overlaps(carriers))
                        foreach (string name in program.GlobalIdentifiers) changed |= carriers.Add(name);
                } while (changed);
                slice.Names.UnionWith(carriers);
                foreach (var entry in entries)
                {
                    if (!program.Functions.TryGetValue(entry.Value, out var functions) || functions.Count != 1 || !functions[0].SignatureComplete)
                        throw new PpException("Missing or ambiguous combined shader entry: " + entry.Value);
                    var function = functions[0];
                    slice.Names.Add(entry.Value);
                    var stageQuery = QueryForStage(query, entry.Key);
                    if (stageQuery == null) continue;
                    // Native D3D vertex programs can reuse the same semantic
                    // family at unrelated indices. Keep the whole family in
                    // the preprocessor demand. Only a proven single-register
                    // field can exclude another index in the current sample.
                    bool vertexStream = stageQuery.VertexStreamOnly && entries.Count == 1;
                    if (vertexStream) slice.IncludeRegion(program, function.Header, function.Begin);
                    // A later variant can introduce the semantic: the shared
                    // demand always includes queried tokens, even when this
                    // representative has none. Avoid tracking unrelated varying
                    // layouts until an input from this stage actually exists.
                    if (!program.Tokens.Any(t => stageQuery.MayDeclareToken(t.Text))) continue;
                    for (int i = function.Header; i < function.Begin; i++)
                        if (stageQuery.MayDeclareToken(program.At(i))) throw new PpException(ShaderProgramInspection.InputIssue);
                    var verified = new HashSet<string>(StringComparer.Ordinal);
                    var active = new HashSet<string>(StringComparer.Ordinal);
                    bool indexed = stageQuery.Semantics.Any(s => s.Index.HasValue);
                    foreach (var parameter in function.Parameters)
                    {
                        if (indexed && parameter.ArrayLength != 0) throw new PpException("Unverified indexed shader input span");
                        Type(parameter.Type);
                    }

                    void Type(string type)
                    {
                        if (InterfaceNumericType(type))
                        {
                            if (indexed && (type.Contains("x") || type.StartsWith("double", StringComparison.Ordinal)))
                                throw new PpException("Unverified indexed shader input span");
                            return;
                        }
                        if (verified.Contains(type)) return;
                        if (active.Count >= 16 || !active.Add(type) || !program.Structs.TryGetValue(type, out var body))
                            throw new PpException("Unverified shader input type: " + type);
                        if (vertexStream)
                        {
                            slice.Names.Add(type);
                            slice.IncludeRegion(program, body.Begin, body.End);
                        }
                        for (int i = body.Begin; i < body.End;)
                        {
                            int begin = i;
                            while (i < body.End && program.At(i) != ";") i++;
                            if (i == body.End) throw new PpException("Incomplete shader input field");
                            int end = i++;
                            while (begin < end && Qualifiers.Contains(program.At(begin))) begin++;
                            if (begin + 2 > end || program.Tokens[begin + 1].Kind != PpTokenKind.Identifier)
                                throw new PpException("Unsupported shader input field");
                            bool single = vertexStream && begin + 4 == end && program.At(begin + 2) == ":" &&
                                InterfaceNumericType(program.At(begin));
                            for (int t = begin; t < end; t++)
                            {
                                string token = program.At(t);
                                if (single && t == end - 1 ? stageQuery.MatchesToken(token) : stageQuery.MayDeclareToken(token))
                                    throw new PpException(ShaderProgramInspection.InputIssue);
                            }
                            Type(program.At(begin)); begin += 2;
                            while (begin < end && program.At(begin) == "[")
                            {
                                if (indexed || begin + 3 > end || program.At(begin + 2) != "]" ||
                                    !int.TryParse(program.At(begin + 1), out int length) || length < 1 || length > 256)
                                    throw new PpException("Unverified shader input array");
                                begin += 3;
                            }
                            if (begin < end && (begin + 2 != end || program.At(begin) != ":" || program.Tokens[begin + 1].Kind != PpTokenKind.Identifier))
                                throw new PpException("Unsupported shader input field declarator");
                        }
                        active.Remove(type); verified.Add(type);
                    }
                }
                slice.Complete = true;
            }
            catch (PpException exception) { slice.Complete = false; slice.Issue = exception.Message; }
            return slice;
        }

        private static bool InterfaceNumericType(string type)
        {
            if (ShaderInputProgram.IsNumericType(type)) return true;
            // These are numeric interface types, not evidence that arithmetic
            // executes at a particular precision. Keep arithmetic proofs separate.
            // https://learn.microsoft.com/windows/win32/direct3dhlsl/dx-graphics-hlsl-scalar
            foreach (string scalar in AdditionalNumericTypes)
            {
                if (!type.StartsWith(scalar, StringComparison.Ordinal)) continue;
                int length = type.Length - scalar.Length;
                return length == 0 || length == 1 && Dimension(type[scalar.Length]) ||
                    length == 3 && Dimension(type[scalar.Length]) && type[scalar.Length + 1] == 'x' && Dimension(type[scalar.Length + 2]);
            }
            return false;
            static bool Dimension(char value) => value >= '1' && value <= '4';
        }

        private static ShaderInputQuery QueryForStage(ShaderInputQuery query, ShaderType stage)
        {
            if (stage == ShaderType.Vertex) return query;
            // User semantics at later stages carry values from the preceding
            // shader; they do not re-read mesh attributes. System values can be
            // introduced by the rasterizer and must still be checked there.
            // https://learn.microsoft.com/windows/win32/direct3dhlsl/dx-graphics-hlsl-semantics
            var semantics = query.Semantics.Where(s => s.Name.StartsWith("SV_", StringComparison.Ordinal) || s.Name == "VPOS" || s.Name == "VFACE").ToArray();
            return semantics.Length == 0 ? null : new ShaderInputQuery(semantics);
        }

        internal static string ValidateDependencies(ShaderPreprocessorGraph graph)
        {
            // GLES may return all entries in the vertex preprocessing response
            // and no fragment response. That sample is usable only if changing
            // the stage cannot alter any inspected interface or queried input.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-BuiltinMacros.html
            return graph.IndeterminateGuard || graph.CodeDependencies.Any(n => n.StartsWith("SHADER_STAGE_", StringComparison.Ordinal))
                ? "Combined shader input interfaces depend on stage-specific preprocessing" : null;
        }
    }
}
