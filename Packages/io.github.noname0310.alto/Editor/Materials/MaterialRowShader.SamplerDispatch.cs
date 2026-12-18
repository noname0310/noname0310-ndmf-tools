using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Noname.AvatarTools.Analysis;
using static Noname.AvatarTools.Materials.MaterialRowBindings;
using Program = Noname.AvatarTools.Materials.MaterialProgramSource.Program;

namespace Noname.AvatarTools.Materials
{
    internal static partial class MaterialRowShader
    {
        internal sealed class IndependentSamplerException : InvalidOperationException
        {
            internal readonly string Symbol;

            internal IndependentSamplerException(string symbol) : base("shared sampler " + symbol) => Symbol = symbol;
        }

        // D3D11 cannot dynamically index a SamplerState. A texture can also
        // borrow another property's sampler in arbitrary helper functions.
        // Specialize the entry once per sampler set, with a constant sampler
        // in each unrolled iteration. Exactly one iteration executes the original
        // body. The ordinary shared-sampler path incurs none of this cost.
        // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-for
        internal sealed class SamplerDispatch
        {
            private const string Iteration = Prefix + "SamplerIteration";
            internal const string End = Prefix + "SamplerEnd";
            private const int MaximumSets = 4;
            private readonly Dictionary<string, Resource> resources = new(StringComparer.Ordinal);
            private readonly int count;

            internal SamplerDispatch(int count) => this.count = count;

            internal bool TryAdd(MaterialRowBindings rows, string symbol)
            {
                if (count > 8 || !symbol.StartsWith("sampler", StringComparison.Ordinal) ||
                    !rows.Textures.TryGetValue(symbol.Substring(7), out var resource) ||
                    resource.SameSampler || !resource.SeparateFirst || resource.HasDecoder) return false;
                return resources.TryAdd(symbol, resource);
            }

            internal static string Alias(string name) => Prefix + "Borrowed_" + name;
            internal bool Contains(string symbol) => resources.ContainsKey(symbol);
            internal IEnumerable<string> Symbols => resources.Keys;

            internal SamplerDispatch For(Program program)
            {
                SamplerDispatch subset = null;
                foreach (var pair in resources)
                {
                    if (!program.Identifiers.Contains(pair.Key) && !program.Directives.Contains(pair.Key)) continue;
                    if (!program.Identifiers.Contains(pair.Value.Name) && !program.Directives.Contains(pair.Value.Name))
                        throw new InvalidOperationException("sampler without a declared image");
                    (subset ??= new SamplerDispatch(count)).resources.Add(pair.Key, pair.Value);
                }
                return subset;
            }

            internal void Declare(StringBuilder header)
            {
                foreach (var key in resources.Keys)
                    header.Append("static SamplerState ").Append(Alias(key)).Append(";\n");
            }

            internal string Start()
            {
                // The index for the actual row data never changes. Share only
                // the literal sampler choices of this program. Multiple images
                // can share a sampler even when they hold different texels.
                var symbols = resources.Keys.ToArray();
                var sets = new List<string[]>(MaximumSets);
                uint remap = 0;
                for (int row = 0; row < count; row++)
                {
                    var choice = new string[symbols.Length];
                    for (int col = 0; col < choice.Length; col++)
                        choice[col] = resources[symbols[col]].SamplerForRow(row, count);
                    int index = sets.FindIndex(previous => previous.SequenceEqual(choice));
                    if (index < 0)
                    {
                        if (sets.Count == MaximumSets)
                            throw new MaterialDrawLimitException("too many independent sampler sets", row);
                        index = sets.Count;
                        sets.Add(choice);
                    }
                    remap |= (uint)index << (row * 2);
                }
                string selector = sets.Count == count ? Selector :
                    "((0x" + remap.ToString("X", System.Globalization.CultureInfo.InvariantCulture) +
                    "u >> (" + Selector + " * 2u)) & 3u)";
                // FXC's heuristic unroll limit depends on the expanded body.
                // A material can use a small feature variant while Unity also
                // imports a larger default variant. The bound is exact for both.
                var code = new StringBuilder("\n[unroll(").Append(sets.Count).Append(")] for (uint ")
                    .Append(Iteration).Append(" = 0u; ")
                    .Append(Iteration).Append(" < ").Append(sets.Count).Append("u; ++").Append(Iteration)
                    .Append(") {\nif (").Append(selector).Append(" == ").Append(Iteration).Append(") {\n");
                for (int col = 0; col < symbols.Length; col++)
                {
                    var alias = Alias(symbols[col]);
                    // FXC cannot nest conditional SamplerState expressions.
                    // Fold one literal choice at a time inside the unrolled
                    // iteration. A shared state needs no extra assignment.
                    code.Append(alias).Append(" = ");
                    if (sets.Count > 1 && sets[0][col] != sets[1][col])
                        code.Append(Iteration).Append(" == 0u ? ").Append(sets[0][col]).Append(" : ")
                            .Append(sets[1][col]);
                    else code.Append(sets[0][col]);
                    code.Append(";\n");
                    for (int i = 2; i < sets.Count; i++)
                    {
                        // For every iteration after zero the assignment above
                        // defaults to the second set. Another sampler may be
                        // the only reason this combination has its own row.
                        if (sets[1][col] == sets[i][col]) continue;
                        code.Append(alias).Append(" = ").Append(Iteration).Append(" == ").Append(i)
                            .Append("u ? ").Append(sets[i][col]).Append(" : ").Append(alias).Append(";\n");
                    }
                }
                return code.ToString();
            }

            internal static string Finish(string type) => "\nuint " + End + " = 0;\n}\n}\n" +
                (type == "void" ? "" : "return (" + type + ")0;\n");

            internal static void Close(Program p, int open, int body, Action<int, string> insert)
            {
                int close = p.Match(body, "{", "}");
                if (close < 0 || open < 2 || p.Tokens[open - 2].Kind != PpTokenKind.Identifier)
                    throw new InvalidOperationException("unsupported sampler dispatch entry");
                insert(p.Tokens[close].Offset, Finish(p.At(open - 2)));
            }
        }
    }
}
