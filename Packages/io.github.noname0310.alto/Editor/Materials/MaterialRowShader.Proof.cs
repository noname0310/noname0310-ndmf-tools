using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using static Noname.AvatarTools.Materials.MaterialRowBindings;

namespace Noname.AvatarTools.Materials
{
    internal static partial class MaterialRowShader
    {
        internal sealed class OccupiedVertexStream : InvalidOperationException
        {
            internal OccupiedVertexStream(string semantic)
                : base("original shader observes vertex stream " + semantic) { }
        }

        internal sealed class ObservedSavedInput : InvalidOperationException
        {
            internal readonly string Symbol;
            internal ObservedSavedInput(string symbol)
                : base("saved input is used by the shader: " + symbol) => Symbol = symbol;
        }

        // Check the active language, including identifiers created by macros
        // and includes. For each expansion, erase only generated plumbing and
        // project each routed read back to the source expression. A successful
        // compile alone would miss a reader of the first row in another variant.
        internal sealed class LinkedProof
        {
            private readonly Dictionary<string, string> declarations = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> reads = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> readByField = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Resource> samples = new(StringComparer.Ordinal);
            private readonly HashSet<string> samplers = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> samplerAliases = new(StringComparer.Ordinal);
            private readonly HashSet<Resource> needsSampler = new();
            private readonly Dictionary<int, List<Resource>> derivedInputs = new();
            private readonly HashSet<string> significant = new(StringComparer.Ordinal) { "static", "{", "," };
            private readonly Dictionary<string, string> invariantDefaults = new(StringComparer.Ordinal);
            // Two groups can produce identical HLSL while one uses a ShaderLab
            // default texture or needs independent samplers. A successful
            // check of the other group does not prove Load or sampler usage.
            internal string ResourceRestrictions { get; }
            internal IReadOnlyDictionary<string, bool> LocalInputs { get; }
            private int observed;
            private string context;

            // Identical pass text can be validated against different source
            // declarations, row bindings, carrier or sampler contracts. Capture
            // that context on the editor thread before starting any workers.
            internal string ValidationContext => context ??= Context();

            private string Context()
            {
                var values = new List<string>
                {
                    ResourceRestrictions, samplesOnly ? "views" : "draw",
                    carrier.Semantic, carrier.InputType, carrier.ColorUv.ToString(),
                    carrier.Lanes.Id + "/" + carrier.Lanes.U + "/" + carrier.Lanes.V
                };
                void Add(Dictionary<string, string> pairs)
                {
                    values.Add(pairs.Count.ToString());
                    foreach (var pair in pairs.OrderBy(p => p.Key, StringComparer.Ordinal))
                    { values.Add(pair.Key); values.Add(pair.Value); }
                }
                Add(declarations); Add(reads); Add(samplerAliases); Add(invariantDefaults);
                foreach (string name in absent.OrderBy(s => s, StringComparer.Ordinal)) values.Add("absent " + name);
                foreach (int pass in facePasses.OrderBy(i => i)) values.Add("face " + pass);
                foreach (var pair in dispatches.OrderBy(p => p.Key))
                    values.Add("dispatch " + pair.Key + " " + string.Join(" ", pair.Value));
                if (LocalInputs != null)
                    foreach (var input in LocalInputs.OrderBy(p => p.Key, StringComparer.Ordinal))
                        values.Add("local " + input.Key + "=" + input.Value);
                foreach (var pair in samples.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    var resource = pair.Value;
                    values.Add(pair.Key); values.Add(resource.Name);
                    values.Add(string.Join(";", resource.CompanionProperties));
                    values.Add(resource.HasDecoder.ToString()); values.Add(resource.SingleRead.ToString());
                    values.Add(resource.Images.Length.ToString());
                    for (int i = 0; i < resource.Images.Length; i++)
                    { values.Add(resource.Binding(i)); values.Add(resource.Sampler(i)); }
                }
                // Values above are HLSL identifiers, flags and generated tokens.
                return ContentFactCache.TextDigest(string.Join("\0", values));
            }

            internal void MarkRead() => System.Threading.Interlocked.Exchange(ref observed, 1);
            private readonly bool samplesOnly;
            private readonly BoundedAnalysisCache<(string, string, string), bool> verified = new(48, 32 * 1024 * 1024);

            private readonly MaterialProgramSource source;
            private readonly Carrier carrier;
            private readonly HashSet<int> facePasses = new();
            private readonly HashSet<string> absent = new(StringComparer.Ordinal);
            private readonly Dictionary<int, string[]> dispatches = new();

            internal LinkedProof(MaterialDrawContract contract, MaterialRowBindings rows,
                MaterialProgramSource source = null, Carrier carrier = default, SamplerDispatch dispatch = null)
            {
                this.source = source;
                this.carrier = carrier;
                LocalInputs = SharedShaderConstantSource.FixedDrawInputs(contract.Rows);
                absent.UnionWith(contract.VerifyAbsent);
                if (contract.CullFields.Count != 0)
                {
                    if (source?.Linked != true) throw new InvalidOperationException("culling requires expanded passes");
                    for (int i = 0; i < source.Programs.Count; i++)
                        if (source.Culling.ForPass(source.Programs[i], contract) != null) facePasses.Add(i);
                    if (facePasses.Count == 0) throw new InvalidOperationException("missing culling pass");
                }
                for (int i = 0; i < contract.Fields.Count; i++)
                {
                    var field = contract.Fields[i];
                    declarations.Add(field.Name, field.Texture ? rows.Textures[field.Name].HlslType : rows.InputType(field));
                    if (field.Texture)
                    {
                        var resource = rows.Textures[field.Name];
                        AddResource(resource, i);
                        void AddMetadata(string suffix)
                        {
                            string name = resource.Name + suffix, reader = MetadataName(i, suffix);
                            declarations.Add(name, "float4");
                            reads.Add(reader, name);
                            readByField.Add(name, reader);
                        }
                        if (resource.RouteTexelSize) AddMetadata("_TexelSize");
                        if (resource.RouteHdr) AddMetadata("_HDR");
                    }
                    else
                    {
                        reads.Add(ReadName(i), field.Name);
                        readByField.Add(field.Name, ReadName(i));
                    }
                }
                if (dispatch != null)
                {
                    if (source?.Linked != true) throw new InvalidOperationException("sampler selection needs expanded passes");
                    foreach (string key in dispatch.Symbols) samplerAliases.Add(key, SamplerDispatch.Alias(key));
                    for (int p = 0; p < source.Programs.Count; p++)
                    {
                        var selected = dispatch.For(source.Programs[p]);
                        if (selected != null) dispatches.Add(p, Tokens(selected.Start()));
                    }
                }
                ResourceRestrictions = IndexInputs();
            }

            internal LinkedProof(MaterialProgramSource source, IReadOnlyList<Resource> resources)
            {
                this.source = source;
                samplesOnly = true;
                foreach (var resource in resources)
                {
                    if (!resource.SingleRead || !resource.SameSampler)
                        throw new InvalidOperationException("a texture view requires a shared decoder and sampler");
                    declarations.Add(resource.Name, "Texture2D");
                    AddResource(resource, 0);
                }
                ResourceRestrictions = "texture views;" + IndexInputs();
            }

            private void AddResource(Resource resource, int index)
            {
                if (!derivedInputs.TryGetValue(resource.Name.Length, out var group))
                    derivedInputs.Add(resource.Name.Length, group = new List<Resource>());
                group.Add(resource);
                if (resource.NeedsSampler) needsSampler.Add(resource);
                if (resource.InvariantDefault) invariantDefaults.Add(resource.Binding(0), resource.Name);
                samples.Add(resource.SingleRead ? resource.Reader : SampleName(index), resource);
                samplers.Add("sampler" + resource.Name);
                if (resource.SameSampler) samplerAliases.Add("sampler" + resource.Name, resource.SharedSampler);
            }

            // Visit each original token once instead of scanning the whole
            // program per texture. Check every possible split because a name
            // may derive from both _Detail and _Detail_Albedo.
            private void CheckDerived(string original, string[] before)
            {
                if (derivedInputs.Count == 0) return;
                foreach (var word in before)
                {
                    if (word.Length < 2) continue;
                    for (int k = word.IndexOf('_', 1); k >= 0; k = word.IndexOf('_', k + 1))
                    {
                        if (!derivedInputs.TryGetValue(k, out var group)) continue;
                        foreach (var input in group)
                            if (input.Derived(word) && !input.Routes(word) &&
                                original.Contains(input.Name + "_"))
                                throw new InvalidOperationException("derived texture property " + word);
                    }
                }
            }

            private string IndexInputs()
            {
                // Only these spellings can start a rewrite or require
                // declaration/sampler checks even if both tokens are equal.
                significant.UnionWith(declarations.Keys);
                significant.UnionWith(samplers);
                significant.UnionWith(invariantDefaults.Keys);
                significant.UnionWith(samples.Keys);
                significant.UnionWith(reads.Keys);
                return string.Join(";", samples.Values
                    .Where(r => r.HasDefault || !samplerAliases.ContainsKey("sampler" + r.Name) || needsSampler.Contains(r))
                    .OrderBy(r => r.Name, StringComparer.Ordinal)
                    .Select(r => r.Name + (r.HasDefault ? ":default" : "") +
                        (samplerAliases.ContainsKey("sampler" + r.Name) ? "" : ":independent") +
                        (needsSampler.Contains(r) ? ":source" : "")));
            }

            internal static string[] Tokens(string normalized)
            {
                // Discard only diagnostic pragmas, as in WithoutDiagnosticPragmas.
                // Copy active spellings once without lexing a second time.
                var tokens = PpLexer.Spellings(normalized);
                int written = 0;
                for (int i = 0; i < tokens.Count; i++)
                {
                    if (tokens[i] == "\n") continue;
                    if (tokens[i] == "#" && i + 2 < tokens.Count && tokens[i + 1] == "pragma" && tokens[i + 2] == "warning")
                    {
                        while (i < tokens.Count && tokens[i] != "\n") i++;
                        continue;
                    }
                    tokens[written++] = tokens[i];
                }
                var result = new string[written];
                tokens.CopyTo(0, result, 0, written);
                return result;
            }

            private static void Require(bool valid, string message)
            {
                if (!valid) throw new InvalidOperationException(message);
            }

            private static string At(string[] code, int pos) => (uint)pos < code.Length ? code[pos] : "";

            // Check every occurrence after expansion. Shared include files
            // often declare all resources even for passes with no reads.
            // Recognize simple uninitialized declarations only. A value in
            // a return, assignment, sampler argument, array or initializer
            // still invalidates the certificate.
            internal static string FirstReference(string[] tokens, HashSet<string> inputs)
            {
                if (inputs.Count == 0) return null;
                for (int i = 0; i < tokens.Length; ++i)
                {
                    if (!inputs.Contains(tokens[i])) continue;
                    if (At(tokens, i + 1) == ";" &&
                        At(tokens, i - 2) is "" or ";" or "{" or "}" or "uniform" &&
                        At(tokens, i - 1) is "Texture2D" or "Texture3D" or "TextureCube" or "Texture2DArray" or "TextureCubeArray" or
                            "SamplerState" or "sampler2D" or "sampler3D" or "samplerCUBE" or
                            "float" or "float2" or "float3" or "float4" or "half" or "half2" or "half3" or "half4" or
                            "int" or "uint" or "bool")
                        continue;
                    return tokens[i];
                }
                return null;
            }

            private static void Take(string[] code, ref int pos, string word)
            {
                if (At(code, pos) != word) throw new InvalidOperationException(
                    "unexpected expanded shader token " + At(code, pos) + " (expected " + word + ")");
                pos++;
            }

            // A source expression can be replicated once per image.
            // Handle simple constructors and unshadowed builtins directly.
            // Verify other numeric helpers on the expanded call graph.
            private static bool PureCall(string[] code, int name)
            {
                string symbol = code[name];
                if (At(code, name - 1) == "." || At(code, name - 1) == "::") return false;
                if (ShaderInputProgram.IsNumericType(symbol)) return true;
                if (!ShaderInputFunctionProof.IsPureIntrinsic(symbol) &&
                    symbol != "fwidth" && symbol != "ddx" && symbol != "ddy") return false;
                // An HLSL definition can shadow the builtin. In that case
                // defer to overload and output-parameter validation.
                for (int i = 1; i + 1 < code.Length; i++)
                {
                    if (code[i] != symbol || code[i + 1] != "(") continue;
                    string prev = code[i - 1];
                    if (PpLexer.IdentifierStart(prev[0]) && prev != "return" || prev == ">" || prev == "]")
                        return false;
                }
                return true;
            }

            private static int ValueArity(string[] code, int open)
            {
                if (At(code, open + 1) == ")") return 0;
                int depth = 0, count = 1;
                for (int i = open + 1; i < code.Length; i++)
                {
                    if (code[i] == "(") depth++;
                    else if (code[i] == ")" && depth-- == 0) return count;
                    else if (code[i] == "," && depth == 0) count++;
                }
                throw new InvalidOperationException("unterminated sample argument");
            }

            private static int SampleEnd(string[] code, int pos, string program, ref TextureFunctionProof functions)
            {
                string method = At(code, pos + 2);
                Require(At(code, pos + 1) == "." && At(code, pos + 3) == "(" &&
                    (method == "Sample" || method == "SampleLevel" || method == "SampleGrad" ||
                     method == "SampleBias" || method == "Load"), "unverified expanded texture operation near " +
                    At(code, pos - 2) + " " + At(code, pos) + " " + method);
                int arity = method == "Load" ? 1 : method == "Sample" ? 2 : method == "SampleGrad" ? 4 : 3;
                return ArgumentsEnd(code, pos + 4, arity, out _, program, ref functions);
            }

            private static int ArgumentsEnd(string[] code, int start, int arity, out int arguments,
                string program, ref TextureFunctionProof functions)
            {
                arguments = 1;
                int nesting = 0;
                for (int i = start; i < code.Length; i++)
                {
                    string token = code[i];
                    if (token == ")")
                    {
                        if (nesting-- > 0) continue;
                        Require(arity == 0 || arity == arguments, "sample uses an optional offset, clamp or status argument");
                        return i + 1;
                    }
                    if (token == "(")
                    {
                        if (PpLexer.IdentifierStart(code[i - 1][0]) && !PureCall(code, i - 1))
                        {
                            Require(At(code, i - 2) != "." && At(code, i - 2) != "::",
                                "unsupported method in sample argument " + code[i - 1]);
                            functions ??= new TextureFunctionProof(program);
                            functions.VerifyValue(code[i - 1], ValueArity(code, i));
                        }
                        nesting++;
                        continue;
                    }
                    if (token == ",") { if (nesting == 0) arguments++; continue; }
                    if (token == "." || token == "-" || token == "+" || token == "*" || token == "/") continue;
                    if (token.Length > 0 && (PpLexer.IdentifierStart(token[0]) || char.IsDigit(token[0]) ||
                        token[0] == '.' && token.Length > 1 && char.IsDigit(token[1]))) continue;
                    throw new InvalidOperationException("nontrivial texture argument");
                }
                throw new InvalidOperationException("unterminated sample");
            }

            private void Argument(string[] before, int pos, string[] after, ref int generated, HashSet<string> declared)
            {
                string value = before[pos];
                if (readByField.TryGetValue(value, out var read))
                {
                    Require(declared.Contains(value) && At(before, pos - 1) != ".", "invalid routed sample argument");
                    Take(after, ref generated, read); Take(after, ref generated, "("); Take(after, ref generated, ")");
                    return;
                }
                if (samplerAliases.TryGetValue(value, out var alias)) value = alias;
                else if (samplers.Contains(value)) throw new IndependentSamplerException(value);
                else if (declarations.ContainsKey(value))
                    throw new InvalidOperationException("unrouted sample argument " + value);
                Take(after, ref generated, value);
            }

            private void CheckSample(string[] before, ref int original, string[] after, ref int generated, Resource resource,
                HashSet<string> declared, string program, ref TextureFunctionProof functions)
            {
                int texture = original;
                int limit;
                if (At(before, original) == resource.Name)
                {
                    limit = SampleEnd(before, original, program, ref functions);
                    if (resource.HasDefault && At(before, original + 2) == "Load")
                        throw new InvalidOperationException("texel load from an implicit default texture");
                }
                else
                {
                    // Preprocessing may add arguments (for example a sampler).
                    // Prove the actual resource position on the expanded call.
                    Require(!resource.HasDecoder && At(before, original - 1) != "." &&
                        At(before, original - 1) != "::" && At(before, original + 1) == "(",
                        "unverified texture argument " + resource.Name);
                    limit = ArgumentsEnd(before, original + 2, 0, out int arguments, program, ref functions);
                    texture = -1;
                    int slot = 0, ordinal = -1, depth = 0;
                    for (int j = original + 2; j < limit - 1; j++)
                    {
                        if (before[j] == "(") { depth++; continue; }
                        if (before[j] == ")") { depth--; continue; }
                        if (depth != 0) continue;
                        if (before[j] == ",") { slot++; continue; }
                        if (before[j] != resource.Name) continue;
                        Require(texture < 0 && (j == original + 2 || before[j - 1] == ",") &&
                            (before[j + 1] == "," || j == limit - 2), "ambiguous texture argument " + resource.Name);
                        texture = j;
                        ordinal = slot;
                    }
                    Require(texture >= 0, "missing texture argument " + resource.Name);
                    functions ??= new TextureFunctionProof(program);
                    string width = functions.Verify(before[original], arguments, ordinal, resource.HlslType);
                    if (width != "float4")
                    {
                        // Without an exact overload the call could implicitly
                        // convert to float4, changing subsequent HLSL operations.
                        string selector = after[generated - 1];
                        bool found = false;
                        for (int i = 1; i + 2 < generated; i++)
                            if (after[i] == selector && after[i - 1] == width &&
                                after[i + 1] == "(" && after[i + 2] == width) { found = true; break; }
                        Require(found, "missing matching texture selector overload");
                    }
                }
                if (needsSampler.Contains(resource))
                    Require(At(before, original + 2) != "Load" &&
                        At(before, original + 4) == "sampler" + resource.Name &&
                        At(before, original + 5) == ",", "decoder requires original sampler");
                if (resource.SingleRead)
                {
                    for (int i = original + 1; i < limit; i++)
                    {
                        if (before[i] == "sampler" + resource.Name) Take(after, ref generated, resource.SharedSampler);
                        else Argument(before, i, after, ref generated, declared);
                    }
                    original = limit;
                    return;
                }
                Take(after, ref generated, "(");
                for (int row = 0; row < resource.Images.Length; row++)
                {
                    if (row != 0) Take(after, ref generated, ",");
                    string binding = resource.Binding(row);
                    for (int i = original; i < limit; i++)
                    {
                        string value = before[i];
                        if (i == texture) Take(after, ref generated, binding);
                        else if (value == "sampler" + resource.Name) Take(after, ref generated, resource.Sampler(row));
                        else Argument(before, i, after, ref generated, declared);
                    }
                }
                Take(after, ref generated, ")");
                original = limit;
            }

            private static bool Header(string[] values, ref int start)
            {
                if (At(values, start) != "static" || At(values, start + 1) != "uint" || At(values, start + 2) != HeaderStart)
                    return false;
                int end = Array.IndexOf(values, HeaderEnd, start + 3);
                Require(end >= 0 && At(values, end + 1) == ";", "missing row declaration boundary");
                start = end + 2;
                return true;
            }

            private bool Signature(string[] values, ref int start)
            {
                if (At(values, start) != ",") return false;
                int next = start + 1;
                bool vertex = At(values, next) == "out";
                if (vertex) next++;
                if (At(values, next + 2) != RowIndex) return false;
                Take(values, ref next, "nointerpolation");
                Take(values, ref next, "uint");
                Take(values, ref next, RowIndex);
                Take(values, ref next, ":");
                Take(values, ref next, SlotSemantic);
                if (!vertex && At(values, next) == "," && At(values, next + 2) == FaceInput)
                {
                    Take(values, ref next, ",");
                    Take(values, ref next, "bool");
                    Take(values, ref next, FaceInput);
                    Take(values, ref next, ":");
                    Take(values, ref next, FaceSemantic);
                }
                if (vertex && (carrier.Separate || At(values, next) == "," && At(values, next + 2) == Incoming))
                {
                    Take(values, ref next, ",");
                    Take(values, ref next, carrier.Separate ? carrier.InputType : "float4");
                    Take(values, ref next, Incoming);
                    Take(values, ref next, ":");
                    Take(values, ref next, carrier.Separate ? carrier.Semantic : "COLOR");
                }
                Require(At(values, next) == ")" || !vertex && At(values, next) == ",", "unexpected parameter after row selector");
                start = next;
                return true;
            }

            private static bool EntryScope(string[] values, ref int start)
            {
                if (values[start] != "{" || At(values, start + 1) != "uint" || At(values, start + 2) != EntryStart)
                    return false;
                int end = Array.IndexOf(values, "}", start + 3);
                Require(end >= 0 && end - start <= 512 &&
                    Array.IndexOf(values, RowIndex, start, end - start) >= 0 &&
                    Array.IndexOf(values, Selector, start, end - start) >= 0, "missing row transport");
                start = end + 1;
                return true;
            }

            internal string Entry(int pass, string stage)
            {
                if (source == null || (uint)pass >= source.Programs.Count) return null;
                return source.Programs[pass].Stages.TryGetValue(stage, out string entry) ? entry : null;
            }

            // A macro can declare an attribute that was not visible in the
            // raw source. Check the actual vertex record on every variant,
            // including passes that have no UV input. A nested record or an
            // unresolved semantic cannot be safely redirected.
            private void VerifyExtraStream(string[] before, string[] after, int pass)
            {
                if (!carrier.Separate && !carrier.ColorUv) return;
                string entry = Entry(pass, "vertex");
                Require(entry != null, "unknown vertex program for UV restoration");
                string type = null, input = null;
                for (int i = 0; i < before.Length; i++)
                {
                    if (before[i] != entry || At(before, i + 1) != "(") continue;
                    int j = i + 2;
                    if (At(before, j) == "in" || At(before, j) == "struct") j++;
                    if (At(before, j + 2) != ")" || At(before, j + 3) != "{" &&
                        (At(before, j + 3) != ":" || At(before, j + 5) != "{")) continue;
                    Require(type == null, "ambiguous UV vertex input");
                    type = before[j]; input = before[j + 1];
                }
                Require(type != null, "missing active vertex declaration");
                string member = null, color = null, reserved = carrier.Semantic;
                bool found = false;
                for (int i = 0; i < before.Length; i++)
                {
                    if (before[i] != "struct" || At(before, i + 1) != type || At(before, i + 2) != "{") continue;
                    Require(!found, "ambiguous active vertex record");
                    found = true;
                    for (int j = i + 3; At(before, j) != "}"; j += 5)
                    {
                        Require(At(before, j + 2) == ":" && At(before, j + 4) == ";", "complex vertex field");
                        string semantic = before[j + 3];
                        if (carrier.ColorUv && ColorSemantic(semantic))
                        {
                            Require(color == null && before[j] == "float4", "UV transport needs a full precision color");
                            color = before[j + 1];
                        }
                        if (carrier.Separate && UvInputs[carrier.Channel].MatchesToken(semantic))
                            throw new OccupiedVertexStream(reserved);
                        if (!carrier.RestoreUv || !UvSemantic(semantic)) continue;
                        Require(member == null && UvType(before[j]), "unsupported active UV declaration");
                        member = before[j + 1];
                    }
                }
                Require(found, "missing active vertex record");
                if (member != null)
                {
                    int begin = Array.IndexOf(after, EntryStart);
                    int end = begin == -1 ? -1 : Array.IndexOf(after, "}", begin);
                    bool restored = false;
                    for (int pos = begin + 1; pos < end; pos++)
                    {
                        if (At(after, pos) != input || At(after, pos + 1) != "." || At(after, pos + 2) != member ||
                            At(after, pos + 3) != "." || At(after, pos + 4) != "xy" || At(after, pos + 5) != "=") continue;
                        int rhs = pos + 6;
                        if (color == null) Take(after, ref rhs, Incoming);
                        else { Take(after, ref rhs, input); Take(after, ref rhs, "."); Take(after, ref rhs, color); }
                        Take(after, ref rhs, "."); Take(after, ref rhs, carrier.ColorUv ? carrier.Lanes.Uv : "yz"); Take(after, ref rhs, ";");
                        restored = true;
                    }
                    Require(restored, "missing original UV restoration");
                }
            }

            // No Unity object access here. The queue can prove several input
            // pairs concurrently while Unity preprocesses the next pass.
            // Cull Off executes additional fragments. A fragment kill cannot
            // reproduce early writes or shader side effects. Check the
            // *expanded* program, including attributes hidden in macros.
            // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/sm5-attributes-earlydepthstencil
            private static void VerifyFaceTest(string[] before, string[] after)
            {
                foreach (var token in before)
                    if (token == "earlydepthstencil" || token == "discard_z" || token == "discard_nz" ||
                        token.StartsWith("RW", StringComparison.Ordinal) || token.StartsWith("Interlocked", StringComparison.Ordinal) ||
                        token.StartsWith("RasterizerOrdered", StringComparison.Ordinal) ||
                        token is "AppendStructuredBuffer" or "ConsumeStructuredBuffer" or "globallycoherent" ||
                        token.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("unsafe fragment side effect for shader culling: " + token);
                int front = Array.IndexOf(after, Front);
                Require(front > 0 && At(after, front - 1) == "bool" && At(after, front + 1) == "=",
                    "missing front-face test");
                string name = At(after, front + 2);
                bool signed = At(after, front + 3) == ">";
                int suffix = front + 3;
                if (signed) { Take(after, ref suffix, ">"); Take(after, ref suffix, "0"); }
                Take(after, ref suffix, ";");
                Take(after, ref suffix, "if");
                int semantic = Array.FindLastIndex(after, front, IsFacing);
                Require(semantic >= 3 && At(after, semantic - 1) == ":" && At(after, semantic - 2) == name &&
                    At(after, semantic - 3) == (signed ? "float" : "bool") &&
                    string.Equals(At(after, semantic), signed ? "VFACE" : FaceSemantic, StringComparison.OrdinalIgnoreCase),
                    "ambiguous active face input");
                int stop = Array.IndexOf(after, "}", suffix);
                Require(stop > suffix && At(after, stop - 2) == "discard" && At(after, stop - 1) == ";",
                    "missing face rejection");
            }

            private static int SkipSamplerDispatch(string[] after, ref int pos, string[] prefix)
            {
                foreach (string token in prefix) Take(after, ref pos, token);
                int depth = 0;
                for (int i = pos; i < after.Length; i++)
                {
                    if (after[i] == "{") depth++;
                    else if (after[i] == "}" && --depth < 0) break;
                    else if (depth == 0 && after[i] == "uint" && At(after, i + 1) == SamplerDispatch.End)
                        return i;
                }
                throw new InvalidOperationException("sampler dispatch does not enclose the active entry");
            }

            private static void EndSamplerDispatch(string[] after, ref int pos)
            {
                Take(after, ref pos, "uint"); Take(after, ref pos, SamplerDispatch.End);
                Take(after, ref pos, "="); Take(after, ref pos, "0"); Take(after, ref pos, ";");
                Take(after, ref pos, "}"); Take(after, ref pos, "}");
                if (At(after, pos) == "return")
                {
                    Take(after, ref pos, "return"); Take(after, ref pos, "(");
                    pos++; // The compiler validates the unreachable return type.
                    Take(after, ref pos, ")"); Take(after, ref pos, "0"); Take(after, ref pos, ";");
                }
                Require(At(after, pos) == "}", "sampler dispatch ends inside the active entry");
            }

            internal string Validate(string original, string generated, int pass = 0, MaterialStageValidation certificate = null)
            {
                Require(!original.Contains(Prefix), "material row symbol collision");
                original = ShaderConstantInputs.Normalize(original);
                generated = ShaderConstantInputs.Normalize(generated);
                var key = (original, generated, (dispatches.Count > 0 ? pass + ":" : "") +
                    (facePasses.Contains(pass) ? "face:" : "") +
                    (carrier.Separate || carrier.ColorUv ? Entry(pass, "vertex") : ""));
                lock (verified)
                    if (verified.TryGetValue(key, out bool priorRead))
                    {
                        if (priorRead) certificate?.MarkRead();
                        return generated;
                    }
                var before = Tokens(original); var after = Tokens(generated);
                string reference = FirstReference(before, absent);
                if (reference != null) throw new ObservedSavedInput(reference);
                VerifyExtraStream(before, after, pass);
                CheckDerived(original, before);
                int a = 0, b = 0, headers = 0, scopes = 0, signatures = 0;
                bool hasRead = facePasses.Contains(pass);
                if (hasRead) VerifyFaceTest(before, after);
                TextureFunctionProof functions = null;
                var declared = new HashSet<string>(StringComparer.Ordinal);
                dispatches.TryGetValue(pass, out var dispatch);
                int dispatchEnd = -1;
                while (b < after.Length)
                {
                    if (b == dispatchEnd)
                    {
                        EndSamplerDispatch(after, ref b);
                        dispatchEnd = -1;
                        continue;
                    }
                    var word = after[b];
                    // No substitution can start on an unchanged, ordinary token.
                    if (a < before.Length && before[a] == word && !significant.Contains(word) &&
                        (samplesOnly || !word.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase)))
                    {
                        a++;
                        b++;
                        continue;
                    }
                    if (Header(after, ref b)) { headers++; continue; }
                    if (!samplesOnly && Signature(after, ref b)) { signatures++; continue; }
                    if (!samplesOnly && EntryScope(after, ref b))
                    {
                        scopes++;
                        if (dispatch != null) dispatchEnd = SkipSamplerDispatch(after, ref b, dispatch);
                        continue;
                    }
                    if (invariantDefaults.TryGetValue(after[b], out var image))
                    {
                        // Validate a direct method receiver or an ordinary
                        // texture argument. Reject shadowing declarations,
                        // member selection and arbitrary token substitution.
                        Require(declared.Contains(image) &&
                            (At(before, a - 1) is "(" or "," && At(before, a + 1) is "," or ")" ||
                             At(before, a - 1) != "." && At(before, a + 1) == "." && At(before, a + 3) == "("),
                            "ambiguous common texture " + image);
                        Take(before, ref a, image);
                        b++;
                        continue;
                    }
                    if (samples.TryGetValue(after[b], out var resource))
                    {
                        Require(declared.Contains(resource.Name), "sample precedes texture declaration");
                        hasRead = true;
                        b++; CheckSample(before, ref a, after, ref b, resource, declared, original, ref functions); continue;
                    }
                    if (reads.TryGetValue(after[b], out var name))
                    {
                        Require(declared.Contains(name), "read precedes scalar declaration");
                        hasRead = true;
                        Take(before, ref a, name);
                        b++; Take(after, ref b, "("); Take(after, ref b, ")");
                        continue;
                    }
                    string token = after[b++];
                    if (samplerAliases.TryGetValue(At(before, a), out var alias) && token == alias)
                    {
                        Require(At(before, a - 1) != "SamplerState" && At(before, a - 1) != ".",
                            "unexpected sampler declaration or member");
                        a++;
                        continue;
                    }
                    if (!samplesOnly && token.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("draw-dependent primitive identifier");
                    if (declarations.TryGetValue(token, out var type))
                    {
                        if (At(before, a - 1) != type || At(before, a + 1) != ";" || !declared.Add(token))
                            throw new InvalidOperationException("unrouted shader access " + token);
                    }
                    else if (samplers.Contains(token))
                    {
                        if (At(before, a - 1) != "SamplerState" || At(before, a + 1) != ";")
                            throw new IndependentSamplerException(token);
                    }
                    Take(before, ref a, token);
                }
                Require(a == before.Length && headers == 1 && scopes == (samplesOnly ? 0 : 2) && signatures == scopes && dispatchEnd < 0,
                    "incomplete linked shader proof");
                if (hasRead) { MarkRead(); certificate?.MarkRead(); }
                lock (verified) verified.Add(key, hasRead, (original.Length + generated.Length) * 2);
                return generated;
            }

            internal void Complete()
            {
                if (System.Threading.Volatile.Read(ref observed) == 0) throw new InvalidOperationException("no live routed read in any variant");
            }
        }
    }
}
