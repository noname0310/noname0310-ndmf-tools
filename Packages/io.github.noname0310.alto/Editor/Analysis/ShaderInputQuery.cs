using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Noname.AvatarTools.Analysis
{
    // An input query is independent of the optimization requesting it. A family
    // matches every numeric semantic index; an indexed entry matches one input.
    internal sealed class ShaderInputQuery
    {
        internal readonly struct Semantic
        {
            internal readonly string Name;
            internal readonly uint? Index;
            internal Semantic(string name, uint? index = null)
            {
                if (string.IsNullOrEmpty(name) || !PpLexer.IdentifierStart(name[0]) ||
                    name.Any(c => !PpLexer.IdentifierPart(c))) throw new ArgumentException("Invalid shader semantic", nameof(name));
                int end = name.Length;
                while (end > 0 && name[end - 1] >= '0' && name[end - 1] <= '9') end--;
                if (end != name.Length)
                {
                    if (!uint.TryParse(name.Substring(end), NumberStyles.None, CultureInfo.InvariantCulture, out uint suffix) ||
                        index.HasValue && index.Value != suffix) throw new ArgumentException("Conflicting shader semantic index", nameof(name));
                    index = suffix; name = name.Substring(0, end);
                }
                Name = name.ToUpperInvariant(); Index = index;
            }
        }

        internal readonly Semantic[] Semantics;
        private readonly HashSet<string> identifiers;
        internal readonly bool UniformQuery;
        internal readonly bool VertexStreamOnly;
        internal readonly string Signature;
        private readonly byte lanes = 0xff;

        // Reflection reports logical xyzw masks. Source and preprocessor
        // proofs can still prove an entire semantic absent. The distinction
        // matters only for a reflected input with a complete component mask.
        internal ShaderInputQuery(byte lanes, params Semantic[] semantics) : this(semantics)
        {
            if (lanes == 0 || lanes > 15) throw new ArgumentOutOfRangeException(nameof(lanes));
            this.lanes = lanes;
            Signature += "|components:" + lanes.ToString(CultureInfo.InvariantCulture);
        }

        // COLOR and TEXCOORD names are reused across shader interfaces.
        // A mesh attribute change can only enter through the vertex stage.
        // Keep this inventory distinct from queries about arbitrary stages.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-ShaderSemantics.html
        private ShaderInputQuery(string stream, uint index, byte mask) : this(mask, new Semantic(stream, index))
        {
            VertexStreamOnly = true;
            Signature = "vertex-stream-v2:" + Signature;
        }

        internal static ShaderInputQuery VertexStream(string name, uint index, byte mask = 15)
        {
            if (name != "TEXCOORD" && name != "COLOR") throw new ArgumentException(nameof(name));
            return new ShaderInputQuery(name, index, mask);
        }

        internal ShaderInputQuery(params Semantic[] semantics)
        {
            if (semantics == null || semantics.Length == 0 || semantics.Any(s => string.IsNullOrEmpty(s.Name)))
                throw new ArgumentException("An input query requires initialized semantics", nameof(semantics));
            Semantics = semantics.GroupBy(s => s.Name + ":" + s.Index, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Index).ToArray();
            Signature = string.Join(";", Semantics.Select(s => s.Name + ":" + (s.Index?.ToString(CultureInfo.InvariantCulture) ?? "*")));
        }

        // Named uniforms use the same preprocessor absence proof as semantics,
        // but identifier spelling is case-sensitive and has no numeric suffix family.
        private ShaderInputQuery(IEnumerable<string> names, bool uniforms = false)
        {
            UniformQuery = uniforms;
            identifiers = new HashSet<string>(names, StringComparer.Ordinal);
            if (identifiers.Count == 0 || identifiers.Any(identifier => string.IsNullOrEmpty(identifier) ||
                !PpLexer.IdentifierStart(identifier[0]) || identifier.Any(c => !PpLexer.IdentifierPart(c))))
                throw new ArgumentException("Invalid shader identifiers", nameof(names));
            Semantics = Array.Empty<Semantic>();
            Signature = (uniforms ? "uniforms:" : "identifiers:") + string.Join(";", identifiers.OrderBy(n => n, StringComparer.Ordinal));
        }
        internal static ShaderInputQuery Identifier(string name) => new(new[] { name });
        internal static ShaderInputQuery Identifiers(IEnumerable<string> names) => new(names);
        internal static ShaderInputQuery Uniform(string name) => new(new[] { name }, true);
        internal static ShaderInputQuery Uniforms(IEnumerable<string> names) => new(names, true);
        internal bool QueriesIdentifier(string name) => identifiers?.Contains(name) == true;
        internal bool MayUseIdentifiers(ShaderPropertyUsage.Proof proof) => identifiers?.Any(proof.MayUseProgramIdentifier) == true;
        internal bool MatchesCompiled(D3DShaderInputs.Input input) => UniformQuery
            ? input.Kind != D3DShaderInputs.InputKind.Semantic && identifiers.Contains(input.Semantic)
            : input.Kind == D3DShaderInputs.InputKind.Semantic && Matches(input.Semantic, input.SemanticIndex);

        internal bool MayReadCompiled(D3DShaderInputs.Input[] inputs, bool uniformsVerified = false)
        {
            // The compiler cache stores the complete reflected inventory. Answer
            // new queries directly; no compilation or per-query disk record is needed.
            // Stripped uniform metadata is unknown, not evidence of absence.
            if (inputs == null || UniformQuery && !uniformsVerified) return true;
            foreach (var input in inputs)
                if ((input.ReadMask & lanes) != 0 && MatchesCompiled(input)) return true;
            return false;
        }

        internal bool Matches(string name, uint index)
        {
            foreach (var semantic in Semantics)
                if (string.Equals(semantic.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    (!semantic.Index.HasValue || semantic.Index.Value == index)) return true;
            return false;
        }

        internal bool MatchesToken(string text) => MatchesToken(text, 0, text.Length);

        // A source declaration can span later semantic indices through an array
        // or matrix. Only native reflection knows that span. Lexical dependency
        // discovery therefore retains the family for indexed queries too.
        internal bool MayDeclareToken(string text)
        {
            if (MatchesToken(text)) return true;
            foreach (var semantic in Semantics)
            {
                if (!semantic.Index.HasValue || text.Length < semantic.Name.Length ||
                    string.Compare(text, 0, semantic.Name, 0, semantic.Name.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                bool numeric = true;
                for (int i = semantic.Name.Length; i < text.Length; i++) if (text[i] < '0' || text[i] > '9') { numeric = false; break; }
                if (numeric) return true;
            }
            return false;
        }

        internal bool MatchesTokens(HashSet<string> tokens)
        {
            if (identifiers != null)
                foreach (string name in identifiers) if (tokens.Contains(name)) return true;
            if (Semantics.Length != 0)
                foreach (string token in tokens) if (MayDeclareToken(token)) return true;
            return false;
        }

        internal bool MatchesToken(string text, int start, int length)
        {
            if (identifiers?.Contains(start == 0 && length == text.Length ? text : text.Substring(start, length)) == true) return true;
            foreach (var semantic in Semantics)
            {
                if (length < semantic.Name.Length || string.Compare(text, start, semantic.Name, 0, semantic.Name.Length,
                    StringComparison.OrdinalIgnoreCase) != 0) continue;
                uint index = 0; bool valid = true;
                for (int i = start + semantic.Name.Length; i < start + length; i++)
                {
                    char c = text[i];
                    if (c < '0' || c > '9') { valid = false; break; }
                    if (!semantic.Index.HasValue) continue;
                    uint digit = (uint)(c - '0');
                    if (index > (uint.MaxValue - digit) / 10) { valid = false; break; }
                    index = index * 10 + digit;
                }
                if (valid && (!semantic.Index.HasValue || semantic.Index.Value == index)) return true;
            }
            return false;
        }

        internal static readonly ShaderInputQuery VertexId = new(new Semantic("SV_VertexID"));
        internal static readonly ShaderInputQuery OtherMeshIndices = new(new Semantic("SV_PrimitiveID"), new Semantic("BLENDINDICES"));
        internal static readonly ShaderInputQuery MeshIndices = new(new Semantic("SV_VertexID"), new Semantic("SV_PrimitiveID"), new Semantic("BLENDINDICES"));
        internal static readonly ShaderInputQuery RigidSkinning = new(MeshIndices.Semantics.Concat(new[] { new Semantic("BLENDWEIGHT") }).ToArray());
        internal static ShaderInputQuery ForMeshChange(bool addSkinning) => addSkinning ? RigidSkinning : MeshIndices;
    }
}
