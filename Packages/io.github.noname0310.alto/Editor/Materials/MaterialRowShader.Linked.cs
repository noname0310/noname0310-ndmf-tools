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
        // Shared sources can declare an input conditionally and can have
        // several alternative entry points. Mark the actual active field at
        // the declaration, leaving the original #if nesting untouched. A
        // separate native check verifies the result after macro expansion.
        private const string HasColor = Prefix + "HasColor";
        private const string RowIndex = Prefix + "Index";
        private const string Incoming = Prefix + "Vertex";
        private const string SlotSemantic = "TEXCOORD15";
        private const string HeaderStart = Prefix + "HeaderStart", HeaderEnd = Prefix + "HeaderEnd";
        private const string EntryStart = Prefix + "EntryStart";
        private static string ReadName(int field) => Prefix + "Read" + field;
        private static string SampleName(int field) => Prefix + "Sample" + field;
        private static string MetadataName(int field, string suffix) => Prefix + suffix.Substring(1) + field;

        private static List<(int Open, int Close, int Body)> Definitions(Program p, string stage)
        {
            var entries = new List<(int, int, int)>();
            string method = p.Stages[stage];
            if (p.Definitions.Contains(method)) throw new InvalidOperationException("macro-generated entry point");
            for (int i = 0; i < p.Tokens.Length; i++)
            {
                if (p.At(i) != method || p.At(i + 1) != "(") continue;
                int close = p.Match(i + 1);
                if (close < 0) throw new InvalidOperationException("unbalanced program declaration");
                int body = close + (p.At(close + 1) == ":" ? 3 : 1);
                if (p.At(body) == "{") entries.Add((i + 1, close, body));
            }
            if (entries.Count == 0) throw new InvalidOperationException("no explicit entry point");
            return entries;
        }

        private static (string Type, string Variable) LinkedInput(Program p, int open, int close)
        {
            int first = p.At(open + 1) == "struct" || p.At(open + 1) == "in" ? open + 2 : open + 1;
            if (first + 2 != close || p.At(first) == "out" || p.At(first) == "inout" ||
                p.Tokens[first].Kind != PpTokenKind.Identifier || p.Tokens[first + 1].Kind != PpTokenKind.Identifier)
                throw new InvalidOperationException("unsupported structured vertex entry");
            return (p.At(first), p.At(first + 1));
        }

        private const string HasUv = Prefix + "HasUv";

        private static bool UvType(string token) => Four(token) ||
            token == "float2" || token == "float3" || token == "half2" || token == "half3";

        private static string MarkInput(Program p, Edits edits, string type, bool uv)
        {
            bool declared = false;
            string member = null;
            for (int i = 0; i < p.Tokens.Length; i++)
            {
                if (p.At(i) != "struct" || p.At(i + 1) != type || p.At(i + 2) != "{") continue;
                int end = p.Match(i + 2, "{", "}");
                if (end < 0) throw new InvalidOperationException("unbalanced vertex structure");
                declared = true;
                for (int j = i + 3; j < end; j++)
                {
                    if (p.At(j) != ":" || !(uv ? UvSemantic(p.At(j + 1)) : ColorSemantic(p.At(j + 1)))) continue;
                    if (!(uv ? UvType(p.At(j - 2)) : Four(p.At(j - 2))) ||
                        p.At(j + 2) != ";" || member != null && member != p.At(j - 1))
                        throw new InvalidOperationException("incompatible vertex field in alternative entry points");
                    member = p.At(j - 1);
                    edits.Insert(p.Tokens[j + 2].Offset + 1, "\n#define " + (uv ? HasUv : HasColor) + " 1\n");
                }
                i = end;
            }
            if (!declared) throw new InvalidOperationException("missing vertex structure");
            return member;
        }

        private static void LinkEntries(Program p, Edits edits, Carrier carrier, string faceMode, SamplerDispatch dispatch)
        {
            var entries = Definitions(p, "vertex");
            var inputs = entries.Select(e => LinkedInput(p, e.Open, e.Close)).ToArray();
            string type = inputs[0].Type;
            if (inputs.Any(pair => pair.Type != type))
                throw new InvalidOperationException("incompatible vertex inputs");
            string color = carrier.Separate ? null : MarkInput(p, edits, type, false);
            string uv = carrier.RestoreUv ? MarkInput(p, edits, type, true) : null;
            if (color != null && !carrier.Restore) throw new InvalidOperationException("unverified vertex alpha");
            if (p.Identifiers.Contains(SlotSemantic) || p.Directives.Contains(SlotSemantic))
                throw new InvalidOperationException("material varying slot is occupied");
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                string vertex = inputs[i].Variable;
                string args = ", out nointerpolation uint " + RowIndex + " : " + SlotSemantic;
                args += carrier.Separate ? ", " + carrier.InputType + " " + Incoming + " : " + carrier.Semantic :
                    "\n#ifndef " + HasColor + "\n, float4 " + Incoming + " : COLOR\n#endif\n";
                edits.Insert(p.Tokens[entry.Close].Offset, args);
                string Read(string input)
                {
                    string body = carrier.Separate ? Selector + " = (uint)" + input + ".x;\n" :
                        Selector + " = (uint)round(saturate(" + input + carrier.Lanes.Member + ") * 255.0);\n";
                    if (uv != null)
                        body += "#ifdef " + HasUv + "\n" + vertex + "." + uv + ".xy = " +
                            input + (carrier.ColorUv ? "." + carrier.Lanes.Uv : ".yz") + ";\n#endif\n";
                    return body;
                }
                string body = Read(Incoming);
                if (color != null)
                {
                    string field = vertex + "." + color;
                    body = "#ifdef " + HasColor + "\n" + Read(field) + carrier.RestoreUvComponents(field, Selector) +
                        field + carrier.Lanes.Member + " = " + carrier.OriginalIdComponent(Selector) + ";\n#else\n" + body + "#endif\n";
                }
                edits.Insert(p.Tokens[entry.Body].Offset + 1, EntryCode(body + carrier.Unpack + RowIndex + " = " + Selector + ";\n") +
                    dispatch?.Start());
                if (dispatch != null) SamplerDispatch.Close(p, entry.Open, entry.Body, edits.Insert);
            }
            var faceMacros = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Definitions(p, "fragment"))
            {
                // D3D requires interpolants before system-generated inputs such
                // as SV_IsFrontFace. A macro may declare the entire tail.
                int first = entry.Open + 1;
                if (p.At(first) == "struct" || p.At(first) == "in") first++;
                if (first + 2 > entry.Close || p.Tokens[first].Kind != PpTokenKind.Identifier ||
                    p.Tokens[first + 1].Kind != PpTokenKind.Identifier || p.At(first + 2) == ":")
                    throw new InvalidOperationException("unsupported fragment signature");
                var argument = p.Tokens[first + 1];
                string parameter = "", gate = "";
                if (faceMode != null)
                {
                    var face = FrontFacing(p, first + 2, entry.Close, edits, faceMacros, out parameter);
                    gate = "bool " + Front + " = " + face + ";\nif ((uint)(" + faceMode + ") == (" +
                        Front + " ? 1u : 2u)) discard;\n";
                }
                edits.Insert(argument.Offset + argument.Length, ", nointerpolation uint " + RowIndex + " : " + SlotSemantic + parameter + " ");
                edits.Insert(p.Tokens[entry.Body].Offset + 1, EntryCode(Selector + " = " + RowIndex + ";\n" + gate) +
                    dispatch?.Start());
                if (dispatch != null) SamplerDispatch.Close(p, entry.Open, entry.Body, edits.Insert);
            }
        }

        private static string EntryCode(string body) => "\n{ uint " + EntryStart + " = 0;\n" + body + "}\n";

        // Stop at an explicit sample expression. Its macro may lower to a
        // number of different overloads. The native proof requires the
        // selected read to exist with identical derivatives and arguments
        // after preprocessing every keyword variant.
        private static void LinkedSamples(Program p, Resource resource, Edits edits, StringBuilder header, int index,
            MaterialDrawContract plan, HashSet<string> sharedBindings = null)
        {
            string name = resource.Name, sampler = "sampler" + name;
            // Token-pasting macros often derive a transform, rotation or
            // other independent numeric input from the texture identifier.
            // Restore only declared companions. Implicit size and residency
            // inputs remain protected by the expanded program proof.
            var aliases = new List<(string Suffix, string Read)>();
            void AddAlias(string property, int field) =>
                aliases.Add((property.Substring(name.Length), field < 0 ? property : ReadName(field) + "()"));
            AddAlias(name + "_ST", plan?.Fields.FindIndex(f => f.TextureTransform == name) ?? -1);
            if (p.Body.Contains("##"))
                foreach (string property in resource.CompanionProperties)
                {
                    if (!property.All(PpLexer.IdentifierPart)) continue;
                    AddAlias(property, plan?.Fields.FindIndex(f => f.Name == property) ?? -1);
                }
            void AliasInputs(string symbol)
            {
                foreach (var item in aliases)
                    header.Append("#define ").Append(symbol).Append(item.Suffix).Append(' ').Append(item.Read).Append('\n');
            }
            if (!resource.SeparateFirst)
                throw new InvalidOperationException("unsupported linked sampler binding");
            if (resource.SingleRead)
            {
                DeclareReader(header, resource);
                AliasInputs(resource.Reader);
                if (p.Body.Contains("##"))
                    header.Append("#define sampler").Append(resource.Reader).Append(' ').Append(resource.SharedSampler).Append('\n');
                foreach (var values in p.Expressions(name))
                {
                    for (int k = 0; k < values.Length; k++)
                    {
                        if (values[k].Text != name || IsDeclaration(values, k)) continue;
                        edits.Replace(values[k], values[k], resource.Reader);
                    }
                }
                return;
            }
            for (int row = 0; row < resource.Images.Length; row++)
            {
                string image = resource.Binding(row);
                if (resource.Encoded(row))
                {
                    // Keep the native calls alongside the packed call. The
                    // selector returns one result after hardware filtering.
                    DeclareReader(header, resource.Page(row));
                    AliasInputs(image);
                    header.Append("#define sampler").Append(image).Append(' ').Append(resource.Sampler(row)).Append('\n');
                    continue;
                }
                if (resource.Shared(row))
                {
                    // Token-pasted companions such as name##_ST still belong to
                    // the logical property. Only the sampled image is shared.
                    // Each pass may declare a different subset of the inputs.
                    string physical = resource.Physical(row);
                    if (sharedBindings.Add(physical))
                        header.Append("Texture2D ").Append(physical).Append(";\n");
                    // Keep the logical name through macro expansion. Otherwise a
                    // nested macro can paste e.g. _ST onto the physical name
                    // before the independent transform is selected.
                    header.Append("static const Texture2D ").Append(image).Append(" = ").Append(physical).Append(";\n");
                }
                else header.Append(resource.HlslType).Append(' ').Append(image).Append(";\n");
                AliasInputs(image);
                if (p.Identifiers.Contains(sampler) || p.Directives.Contains(sampler) || p.Body.Contains("##"))
                {
                    if (resource.OwnsSampler(row) && (!resource.Shared(row) || sharedBindings.Add(resource.Sampler(row))))
                        header.Append("SamplerState ").Append(resource.Sampler(row)).Append(";\n");
                    if (!resource.OwnsSampler(row) || resource.Shared(row))
                        // Token pasting can construct sampler##texture in a
                        // nested macro. An alias covers that case as well as
                        // direct uses, including conditional sampler redirects.
                        header.Append("#define sampler").Append(image).Append(' ').Append(resource.Sampler(row)).Append('\n');
                }
            }
            if (resource.InvariantDefault)
            {
                // This is an identity substitution, not a new sample. Keep
                // multi-texture helper calls, out arguments and evaluation order
                // exactly as authored. The expansion must still compare 1:1.
                foreach (var tokens in p.Expressions(name))
                    for (int i = 0; i < tokens.Length; i++)
                        if (tokens[i].Text == name && !IsDeclaration(tokens, i))
                            edits.Replace(tokens[i], tokens[i], resource.Binding(0));
                return;
            }
            string helper = SampleName(index);
            bool valueCall = false;
            foreach (var tokens in p.Expressions(name))
                valueCall |= ExpandSamples(p, tokens, resource, edits, helper);
            void Emit(string type)
            {
                header.Append(type).Append(' ').Append(helper).Append("(");
                for (int row = 0; row < resource.Images.Length; row++)
                    header.Append(row == 0 ? "" : ", ").Append(type).Append(" s").Append(row);
                header.Append(") { return ");
                for (int row = 0; row < resource.Images.Length - 1; row++)
                    header.Append(resource.ImageIndex).Append(" == ").Append(row).Append("u ? s").Append(row).Append(" : ");
                header.Append("s").Append(resource.Images.Length - 1).Append("; }\n");
            }
            Emit("float4");
            if (valueCall)
            {
                // Native overload resolution retains the exact width of a
                // pure helper result. The linked proof also checks the width
                // of the active call after preprocessing.
                Emit("float3");
                Emit("float2");
                Emit("float");
            }
        }

        private static bool IsDeclaration(PpToken[] tokens, int index)
        {
            string At(int i) => (uint)i < tokens.Length ? tokens[i].Text : "";
            return At(index + 1) == ";" || At(index - 1) == "(" && At(index + 1) == ")" && At(index + 2) == ";";
        }

        private static int MatchExpression(PpToken[] tokens, int open)
        {
            int level = 1;
            for (int i = open + 1; i < tokens.Length; i++)
            {
                if (tokens[i].Text == "(") level++;
                else if (tokens[i].Text == ")" && --level == 0) return i;
            }
            return -1;
        }

        private static bool ExpandSamples(Program program, PpToken[] tokens, Resource resource, Edits edits, string helper)
        {
            string name = resource.Name;
            bool valueCall = false;
            string At(int i) => (uint)i < tokens.Length ? tokens[i].Text : "";
            for (int i = 0; i < tokens.Length; i++)
            {
                if (At(i) != name) continue;
                if (IsDeclaration(tokens, i))
                    continue; // A verbatim declaration is required by the native proof.
                int start, open;
                if (At(i + 1) == "." && At(i + 3) == "(")
                { start = i; open = i + 3; }
                else if (MaterialProgramSource.Program.TextureArgument(tokens, i, out open, out int ordinal))
                {
                    start = open - 1;
                    valueCall |= ordinal > 0 || !program.Definitions.Contains(At(start));
                }
                else throw new InvalidOperationException("unsupported indirect texture use " + name);
                int end = MatchExpression(tokens, open);
                if (start < 0 || end < 0) throw new InvalidOperationException("unbalanced texture expression");
                edits.Expand(tokens[start], tokens[end], lowered => ExpandRead(lowered, resource, helper));
                i = end;
            }
            return valueCall;
        }

        private static string ExpandRead(string lowered, Resource resource, string helper)
        {
            var tokens = PpLexer.Lex(lowered, trackOffsets: true).Where(t =>
                t.Text == resource.Name || t.Text == "sampler" + resource.Name).ToArray();
            if (tokens.Count(t => t.Text == resource.Name) != 1 || lowered.Length > 65536)
                throw new InvalidOperationException("ambiguous texture read " + resource.Name);
            var expression = new StringBuilder(helper + "(");
            for (int row = 0; row < resource.Images.Length; row++)
            {
                if (row != 0) expression.Append(", ");
                int last = 0;
                foreach (var t in tokens)
                {
                    expression.Append(lowered, last, t.Offset - last);
                    if (t.Text != resource.Name) expression.Append("sampler");
                    expression.Append(resource.Binding(row));
                    last = t.Offset + t.Length;
                }
                expression.Append(lowered, last, lowered.Length - last);
            }
            return expression.Append(")").ToString();
        }

        // An image shared between otherwise independent draws only needs a
        // material-local selector. Do not add a vertex attribute or a varying.
        internal static string TextureViews(MaterialProgramSource source, IReadOnlyList<Resource> views)
        {
            if (source.Issue != null) throw new InvalidOperationException(source.Issue);
            if (source.Text.Contains(Prefix) || source.Layout.Properties < 0 ||
                source.Layout.Programs.Any(b => b.Offset < source.Layout.Properties))
                throw new InvalidOperationException("unsupported shader properties or identifier collision");
            var properties = new StringBuilder();
            foreach (var view in views)
            {
                properties.Append("\n[HideInInspector] ").Append(view.ViewIndex).Append(" (\"Image index\", Float) = 0\n");
                properties.Append("[HideInInspector][NoScaleOffset] ").Append(view.PackedName)
                    .Append(" (\"Image data\", 2D) = \"white\" {}\n");
            }

            string text = source.Text;
            foreach (var p in source.Programs.OrderByDescending(p => p.Offset))
            {
                var edits = new Edits();
                var header = new StringBuilder("\nstatic uint ").Append(HeaderStart).Append(";\n");
                foreach (var view in views)
                {
                    if (!p.Identifiers.Contains(view.Name) && !p.Directives.Contains(view.Name)) continue;
                    header.Append("float ").Append(view.ViewIndex).Append(";\n");
                    LinkedSamples(p, view, edits, header, 0, null);
                }
                header.Append("static uint ").Append(HeaderEnd).Append(";\n");
                string program = header + RouteSamplers(edits.Apply(p.Body), views);
                text = text.Remove(p.Offset, p.Length).Insert(p.Offset, p.Prefix + "\n" + program + "\n" + p.Suffix);
            }
            return Finish(source, text, properties.ToString(), "Textures");
        }

        // Unity supplies dimensions and HDR decoding information for the
        // physical binding. Do not bake them from the editor import settings.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
        private static void RouteMetadata(Resource resource, int index, string suffix, NumericReads reads,
            StringBuilder header, HashSet<string> shared)
        {
            if (resource.HasDecoder || !resource.SeparateFirst)
                throw new InvalidOperationException("missing independent texture metadata");
            for (int i = 0; i < resource.Images.Length; i++)
            {
                string property = resource.Physical(i) + suffix;
                if (shared == null || shared.Add(property)) header.Append("float4 ").Append(property).Append(";\n");
            }
            string read = MetadataName(index, suffix);
            header.Append("float4 ").Append(read).Append("() { return ");
            for (int i = 0; i < resource.Images.Length; i++)
            {
                if (i + 1 < resource.Images.Length)
                    header.Append(resource.ImageIndex).Append(" == ").Append(i).Append("u ? ");
                header.Append(resource.Physical(i)).Append(suffix);
                if (i + 1 < resource.Images.Length) header.Append(" : ");
            }
            header.Append("; }\n");
            reads.Add(resource.Name + suffix, "float4", read);
        }

        // A linked program can contain hundreds of fields. Scan its token
        // stream once, retaining the per-replacement parameter scope of macros.
        private sealed class NumericReads
        {
            private readonly Dictionary<string, (string Type, string Read)> fields = new(StringComparer.Ordinal);

            internal void Add(string name, string type, string read)
            {
                if (!fields.TryAdd(name, (type, read + "()")))
                    throw new InvalidOperationException("duplicate routed field " + name);
            }

            internal void Apply(Program p, Edits edits)
            {
                if (fields.Count == 0) return;
                Visit(p.Tokens, null);
                if (fields.Keys.Any(p.Directives.Contains))
                    foreach (var macro in p.Macros) Visit(macro.Tokens, macro);

                void Visit(PpToken[] tokens, Program.Macro macro)
                {
                    string At(int i) => (uint)i < tokens.Length ? tokens[i].Text : "";
                    for (int i = 0; i < tokens.Length; i++)
                    {
                        string name = tokens[i].Text;
                        if (!fields.TryGetValue(name, out var field)) continue;
                        if (macro != null && (!p.Directives.Contains(name) || macro.Parameters?.Contains(name) == true)) continue;
                        if (At(i + 1) == ";" && (At(i - 1) == field.Type || p.Definitions.Contains(At(i - 1)))) continue;
                        // Inactive branches may declare their own local default.
                        // The expanded proof still rejects active shadows or writes.
                        if (At(i + 1) == "=" && ShaderInputProgram.IsNumericType(At(i - 1))) continue;
                        if (At(i - 1) == "." || At(i + 1) == "=")
                            throw new InvalidOperationException("scoped or writable field " + name);
                        edits.Replace(tokens[i], tokens[i], field.Read);
                    }
                }
            }
        }

        private static string LinkedProgram(Program p, MaterialDrawContract plan, MaterialRowBindings rows, Carrier carrier,
            string face, SamplerDispatch dispatch)
        {
            var edits = new Edits();
            var reads = new NumericReads();
            LinkEntries(p, edits, carrier, face == null ? null : rows.Value(plan.Fields.Single(f => f.Name == face)), dispatch);
            var sharedBindings = rows.SharesBindings ? new HashSet<string>(StringComparer.Ordinal) : null;
            var header = new StringBuilder("\nstatic uint " + HeaderStart + ";\n").Append(rows.Header());
            carrier.DeclarePalette(header);
            for (int f = 0; f < plan.Fields.Count; f++)
            {
                var field = plan.Fields[f];
                if (field.Texture)
                {
                    var resource = rows.Textures[field.Name];
                    if (resource.RouteTexelSize) RouteMetadata(resource, f, "_TexelSize", reads, header, sharedBindings);
                    if (resource.RouteHdr) RouteMetadata(resource, f, "_HDR", reads, header, sharedBindings);
                }
                if (!p.Identifiers.Contains(field.Name) && !p.Directives.Contains(field.Name)) continue;
                if (field.Texture)
                {
                    LinkedSamples(p, rows.Textures[field.Name], edits, header, f, plan, sharedBindings);
                    continue;
                }
                string type = rows.InputType(field);
                header.Append(type).Append(' ').Append(ReadName(f)).Append("() { return ").Append(rows.Value(field)).Append("; }\n");
                reads.Add(field.Name, type, ReadName(f));
            }
            reads.Apply(p, edits);
            dispatch?.Declare(header);
            header.Append("static uint ").Append(HeaderEnd).Append(";\n");
            return header + RouteSamplers(edits.Apply(p.Body), rows.Textures.Values, dispatch);
        }

        private static string RouteSamplers(string body, IEnumerable<Resource> resources, SamplerDispatch dispatch = null)
        {
            // Re-route external sampler uses only when all source rows have
            // the same hardware state. Do this after expansion so references
            // inside another routed texture can never overlap the first edit.
            var sources = resources.ToDictionary(r => "sampler" + r.Name, StringComparer.Ordinal);
            if (sources.Count == 0) return body;
            var fixups = new Edits();
            var tokensWithMacros = PpLexer.Lex(body, trackOffsets: true).ToArray();
            for (int i = 0; i < tokensWithMacros.Length; i++)
            {
                var t = tokensWithMacros[i];
                if (t.Text == "#" && i + 2 < tokensWithMacros.Length)
                {
                    string directive = tokensWithMacros[i + 1].Text;
                    // Preserve the original feature tests. Generated names
                    // must never change whether a conditional is entered.
                    if (directive != "define" && directive != "undef")
                    {
                        while (i < tokensWithMacros.Length && tokensWithMacros[i].Kind != PpTokenKind.Newline) i++;
                        continue;
                    }
                    i += 2;
                    string name = tokensWithMacros[i].Text;
                    if (!sources.TryGetValue(name, out var source)) continue;
                    // A pass may temporarily substitute a different sampler
                    // for the main one. Mirror the binding at the same source
                    // location, with its original #if / #undef lifetime. The
                    // expanded proof still checks every selected sampler.
                    bool define = directive == "define";
                    int end = i + 1;
                    while (end < tokensWithMacros.Length && tokensWithMacros[end].Kind != PpTokenKind.Newline) end++;
                    if (end != i + (define ? 2 : 1) || define && tokensWithMacros[i + 1].Kind != PpTokenKind.Identifier)
                        throw new InvalidOperationException("unsupported sampler substitution " + name);
                    var mirror = new StringBuilder();
                    for (int row = 0; row < (source.SingleRead ? 1 : source.Images.Length); row++)
                    {
                        // Aliases track the lifetime of their owner's redirect.
                        if (!source.OwnsSampler(row)) continue;
                        // A property-specific redirect must never change the
                        // sampler seen by an unrelated logical input.
                        if (!source.SingleRead && source.Shared(row))
                            throw new InvalidOperationException("independent sampler override on a shared binding");
                        string target = source.SingleRead ? source.SharedSampler : source.Sampler(row);
                        if (target == name) continue;
                        mirror.Append('#').Append(directive).Append(' ').Append(target);
                        if (define) mirror.Append(' ').Append(name);
                        mirror.Append('\n');
                    }
                    fixups.Insert(t.Offset, mirror.ToString());
                    continue;
                }
                if (sources.TryGetValue(t.Text, out var alias) && !IsDeclaration(tokensWithMacros, i))
                {
                    if (alias.SameSampler) fixups.Replace(t, t, alias.SharedSampler);
                    else if (dispatch?.Contains(t.Text) == true) fixups.Replace(t, t, SamplerDispatch.Alias(t.Text));
                }
            }
            return fixups.Apply(body);
        }
    }
}
