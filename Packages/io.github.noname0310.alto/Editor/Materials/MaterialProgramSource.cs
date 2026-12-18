using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    // Keep each explicit program in its original compilation unit. A lexical
    // proof covers inactive branches too. Unknown imports, hidden code
    // generators and synthetic identifiers cannot certify an input contract.
    internal sealed class MaterialProgramSource
    {
        internal sealed class Program
        {
            internal readonly string Body;
            internal readonly PpToken[] Tokens;
            internal readonly Dictionary<string, string> Stages = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Directives = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Definitions = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Identifiers = new(StringComparer.Ordinal);
            internal readonly List<string> Includes = new();
            internal readonly int Offset, Length;
            internal readonly string Prefix, Suffix;

            internal Program(string body, int offset, int length, string prefix, string suffix, bool linked = false)
            {
                Body = body; Offset = offset; Length = length; Prefix = prefix; Suffix = suffix;
                var raw = PpLexer.Lex(body, trackOffsets: true);
                var code = new List<PpToken>();
                for (int i = 0; i < raw.Count; i++)
                {
                    var t = raw[i];
                    if (t.Kind == PpTokenKind.Newline) continue;
                    if (!linked && t.Text == "##" || t.Text == "__LINE__" || t.Text == "__COUNTER__" || t.Text == "__FILE__")
                        throw new InvalidOperationException("synthetic identifier or source-dependent macro");
                    if (t.Text != "#")
                    {
                        if (t.Kind == PpTokenKind.Identifier) Identifiers.Add(t.Text);
                        code.Add(t);
                        continue;
                    }
                    int end = i + 1;
                    while (end < raw.Count && raw[end].Kind != PpTokenKind.Newline)
                    {
                        if (!linked && raw[end].Text == "##" || raw[end].Text == "#" || raw[end].Text == "__LINE__" ||
                            raw[end].Text == "__COUNTER__" || raw[end].Text == "__FILE__")
                            throw new InvalidOperationException("unsupported preprocessor substitution");
                        if (raw[end].Kind == PpTokenKind.Identifier) Directives.Add(raw[end].Text);
                        end++;
                    }
                    if (i + 2 < end && (raw[i + 1].Text == "define" || raw[i + 1].Text == "undef"))
                        Definitions.Add(raw[i + 2].Text);
                    if (i + 2 < end && raw[i + 1].Text == "include") Includes.Add(raw[i + 2].Text);
                    if (i + 2 < end && raw[i + 1].Text == "pragma")
                    {
                        string pragma = raw[i + 2].Text;
                        if (pragma == "surface" ||
                            pragma == "geometry" || pragma == "hull" || pragma == "domain" || pragma == "raytracing" ||
                            pragma == "instancing_options" || !linked && pragma == "multi_compile_instancing")
                            throw new InvalidOperationException("unsupported shader stage or generated program");
                        if ((pragma == "vertex" || pragma == "fragment") && (end != i + 4 ||
                            !Stages.TryAdd(pragma, raw[i + 3].Text)))
                            throw new InvalidOperationException("ambiguous entry point");
                    }
                    i = end - 1;
                }
                Tokens = code.ToArray();
                // Linked programs also need the original macro bodies for row
                // routing. Reuse this token stream while its offsets are live.
                if (linked) replacements = ReadDefinitions(raw);
            }

            // Retain original offsets inside replacement lists. A macro is
            // edited only in its body, never in its formal arguments, tests,
            // or name. The linked verifier still checks every active expansion.
            private List<Macro> replacements;
            internal sealed class Macro
            {
                internal string Name;
                internal string[] Parameters;
                internal PpToken[] Tokens;
                internal int End;
            }

            internal List<Macro> Macros => replacements ??= ReadDefinitions(PpLexer.Lex(Body, trackOffsets: true));
            private static List<Macro> ReadDefinitions(List<PpToken> raw)
            {
                var list = new List<Macro>();
                for (int i = 0; i + 2 < raw.Count; i++)
                {
                    if (raw[i].Text != "#" || raw[i + 1].Text != "define") continue;
                    var name = raw[i + 2];
                    int start = i + 3, end = start;
                    while (end < raw.Count && raw[end].Kind != PpTokenKind.Newline) end++;
                    i = end;
                    string[] parameters = null;
                    if (start < end && raw[start].Text == "(" && raw[start].Offset == name.Offset + name.Length)
                    {
                        var ids = new List<string>();
                        start++;
                        while (start < end && raw[start].Kind == PpTokenKind.Identifier)
                        {
                            ids.Add(raw[start++].Text);
                            if (start >= end || raw[start].Text != ",") break;
                            start++;
                        }
                        if (start == end || raw[start].Text != ")")
                        {
                            list.Add(new Macro { Name = name.Text, Tokens = Array.Empty<PpToken>() });
                            continue;
                        }
                        start++;
                        parameters = ids.ToArray();
                    }
                    list.Add(new Macro
                    {
                        Name = name.Text, Parameters = parameters, End = raw[end - 1].Offset + raw[end - 1].Length,
                        Tokens = raw.GetRange(start, end - start).ToArray()
                    });
                }
                return list;
            }

            // Linked includes can contain hundreds of thousands of tokens.
            // Index the same lexical declaration patterns once per program,
            // including inactive branches. Report conflicts only for names
            // actually requested by the material, as in the per-field scan.
            private Dictionary<string, string> scalarTypes;

            internal string ScalarType(string name)
            {
                if (!Identifiers.Contains(name)) return null;
                scalarTypes ??= IndexScalarTypes();
                if (!scalarTypes.TryGetValue(name, out var type)) return null;
                return type ?? throw new InvalidOperationException("conflicting scalar declarations " + name);
            }

            private Dictionary<string, string> IndexScalarTypes()
            {
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                Dictionary<string, string> aliases = null;
                for (int i = 2; i < Tokens.Length; i++)
                {
                    if (Tokens[i].Text != ";") continue;
                    string type = Tokens[i - 2].Text;
                    if (Definitions.Contains(type))
                    {
                        if (aliases == null)
                        {
                            aliases = new Dictionary<string, string>(StringComparer.Ordinal);
                            foreach (var macro in Macros)
                                if (macro.Parameters == null && macro.Tokens.Length == 1)
                                    Record(aliases, macro.Name, macro.Tokens[0].Text);
                        }
                        if (!aliases.TryGetValue(type, out type)) continue;
                    }
                    if (type is "int" or "uint" or "bool") Record(result, Tokens[i - 1].Text, type);
                }
                return result;

                static void Record(Dictionary<string, string> map, string key, string value)
                {
                    if (map.TryGetValue(key, out var old) && old != value) value = null;
                    map[key] = value;
                }
            }

            internal IEnumerable<PpToken[]> Expressions(string name)
            {
                yield return Tokens;
                if (!Directives.Contains(name)) yield break;
                foreach (var m in Macros)
                    if ((m.Parameters == null || !m.Parameters.Contains(name)) &&
                        Array.Exists(m.Tokens, token => token.Text == name)) yield return m.Tokens;
            }

            internal string At(int index) => index < 0 || index >= Tokens.Length ? "" : Tokens[index].Text;

            // Find a resource passed by name, at any argument position.
            // Skip commas belonging to earlier nested calls. More complex
            // expressions need a real type/overload proof and stay untouched.
            internal static bool TextureArgument(PpToken[] tokens, int at, out int open, out int ordinal)
            {
                open = -1;
                ordinal = 0;
                if (at <= 0 || at + 1 >= tokens.Length ||
                    (tokens[at - 1].Text != "(" && tokens[at - 1].Text != ",") ||
                    (tokens[at + 1].Text != ")" && tokens[at + 1].Text != ",")) return false;
                int depth = 0;
                for (int i = at - 1; i > 0; i--)
                {
                    string token = tokens[i].Text;
                    if (token == ";" || token == "{" || token == "}" || token == "[" || token == "]") return false;
                    if (token == ")") depth++;
                    if (token == "," && depth == 0) ordinal++;
                    if (token != "(") continue;
                    if (depth > 0) { depth--; continue; }
                    if (tokens[i - 1].Kind != PpTokenKind.Identifier ||
                        i >= 2 && (tokens[i - 2].Text == "." || tokens[i - 2].Text == "::")) return false;
                    open = i;
                    return true;
                }
                return false;
            }

            internal int Match(int start, string open = "(", string close = ")")
            {
                if (At(start) != open) return -1;
                int depth = 1;
                for (int i = start + 1; i < Tokens.Length; i++)
                {
                    if (At(i) == open) depth++;
                    if (At(i) == close && --depth == 0) return i;
                }
                return -1;
            }

            // Every observable use must be a direct component selection on
            // the actual sampling expression. A sampler parameter passed through
            // a helper, a macro argument, a returned vector or an aliased texture
            // cannot certify that the unused high components are dead.
            internal bool CheckReads(string name, ref bool sampled, ref int width, ref bool normalized)
            {
                if (Directives.Contains(name)) return false;
                if (!Identifiers.Contains(name)) return true;
                bool declared = false;
                for (int i = 0; i < Tokens.Length; i++)
                {
                    if (At(i) != name) continue;
                    if (At(i + 1) == ";" && (At(i - 1) == "sampler2D" || At(i - 1) == "Texture2D" ||
                        At(i - 1) == ">" && At(i - 2) == "float4" && At(i - 3) == "<" && At(i - 4) == "Texture2D"))
                    { if (declared) return false; declared = true; continue; }
                    int open;
                    string op;
                    if (At(i - 1) == "(" && At(i + 1) == ",") { open = i - 1; op = At(i - 2); }
                    else if (At(i + 1) == "." && At(i + 3) == "(") { open = i + 3; op = At(i + 2); }
                    else return false;
                    if (Definitions.Contains(op)) return false;
                    switch (op)
                    {
                        case "Sample": case "tex2D": break;
                        case "SampleGrad": case "SampleLevel": case "SampleBias": case "Load":
                        case "tex2Dbias": case "tex2Dgrad": case "tex2Dlod": normalized = false; break;
                        default: return false;
                    }
                    int end = Match(open);
                    if (end < 0) return false;
                    string mask = At(end + 2);
                    // Keep the physical lane numbers. A read of .g needs an
                    // RG format even if the shader never reads .r.
                    if (At(end + 1) != "." || mask.Length == 0 || mask.Length > 4 || Definitions.Contains(mask)) width = 4;
                    else foreach (char lane in mask)
                        width = Math.Max(width, lane == 'x' || lane == 'r' ? 1 : lane == 'y' || lane == 'g' ? 2 : 4);
                    sampled = true;
                }
                return declared;
            }
        }

        internal readonly string Text, Path, ShaderName;
        internal readonly ShaderVertexIdRewriter.Layout Layout;
        internal readonly List<Program> Programs = new();
        internal readonly string Issue;
        internal readonly bool Linked;
        private MaterialCullState culling;
        internal MaterialCullState Culling => culling ??= new MaterialCullState(this);
        private readonly bool captureBlocked;

        // Return only a sampling query. The parsed program must never
        // escape into code generation, draw merging or resource pruning.
        internal TextureSamplingAnalysis CaptureSampling(Shader shader, ShaderPropertyUsage.Proof proof)
        {
            if (!captureBlocked) return null;
            var inspected = new MaterialProgramSource(shader, true, true);
            return inspected.Issue == null ? new TextureSamplingAnalysis(inspected, proof, shader) : null;
        }

        // Resolve leading shader-wide and subshader-wide blocks in their
        // original order. One subshader ensures the destination of every block
        // is unambiguous. UsePass and generated entry points still require a
        // separate proof of the owning compilation unit.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/shader-shaderlab-code-blocks.html
        internal static string ExpandShared(string text, ShaderVertexIdRewriter.Layout layout)
        {
            if (!layout.Programs.Any(p => p.Prefix.EndsWith("INCLUDE", StringComparison.Ordinal))) return text;
            var active = new System.Text.StringBuilder();
            var result = new System.Text.StringBuilder(text.Length);
            int previous = 0, depth = 0, subshaders = 0;
            bool seen = false;
            string language = null;
            foreach (var block in layout.Programs)
            {
                string before = text.Substring(previous, block.Offset - previous);
                result.Append(before);
                foreach (var t in PpLexer.Lex(before))
                {
                    if (t.Text == "{") depth++;
                    if (t.Text == "}") depth--;
                    if (depth == 1 && string.Equals(t.Text, "SubShader", StringComparison.OrdinalIgnoreCase)) subshaders++;
                }
                language ??= block.Suffix;
                if (language != block.Suffix) throw new InvalidOperationException("mixed shared program languages");
                if (block.Prefix.EndsWith("INCLUDE", StringComparison.Ordinal))
                {
                    if (seen || depth != 1 && depth != 2)
                        throw new InvalidOperationException("ambiguous shared block scope");
                    active.Append('\n').Append(block.Body).Append('\n');
                }
                else
                {
                    if (depth != 3 || subshaders != 1) throw new InvalidOperationException("ambiguous subshader scope");
                    seen = true;
                    result.Append(block.Prefix).Append(active).Append(block.Body).Append(block.Suffix);
                }
                previous = block.Offset + block.Length;
            }
            return result.Append(text, previous, text.Length - previous).ToString();
        }

        internal MaterialProgramSource(Shader shader, bool linked = false, MaterialShaderSources sources = null)
            : this(shader, linked, false, sources) { }

        private MaterialProgramSource(Shader shader, bool linked, bool inspectCapture, MaterialShaderSources sources = null)
        {
            Linked = linked;
            ShaderName = shader != null ? shader.name : null;
            try
            {
                sources ??= new MaterialShaderSources();
                if (!sources.TryRead(shader, out Text, out Path))
                    throw new InvalidOperationException("shader source unavailable");
                if (linked) Text = MaterialPassSource.Resolve(shader, Text, Path, inspectCapture, sources);
                var layout = ShaderVertexIdRewriter.Layout.Parse(Text, allowSharedPrograms: true, allowDependencies: linked);
                string expanded = ExpandShared(Text, layout);
                Layout = ReferenceEquals(expanded, Text) ? layout : ShaderVertexIdRewriter.Layout.Parse(expanded, allowDependencies: linked);
                Text = expanded;
                string directory = System.IO.Path.GetDirectoryName(Path);
                foreach (var block in Layout.Programs)
                {
                    var body = ShaderSourceExpansion.Expand(block.Body, directory, new HashSet<string>(), 0, retainUnresolvedIncludes: linked);
                    var program = new Program(body, block.Offset, block.Length, block.Prefix, block.Suffix, linked);
                    if (!program.Stages.ContainsKey("vertex") || !program.Stages.ContainsKey("fragment"))
                        throw new InvalidOperationException("missing explicit entry point");
                    Programs.Add(program);
                }
            }
            catch (Exception e) when (e is PpException || e is InvalidOperationException || e is ArgumentException || e is IOException ||
                e is UnauthorizedAccessException || e is NotSupportedException || e is OverflowException)
            {
                captureBlocked = e is MaterialPassSource.CapturePassException;
                Issue = e.Message;
            }
        }

        internal bool Reads(string name, out int width, out bool normalized)
        {
            width = 1;
            normalized = true;
            bool sampled = false;
            if (Issue != null || Linked) return false;
            foreach (var program in Programs)
            {
                if (!program.CheckReads(name, ref sampled, ref width, ref normalized)) return false;
                foreach (var word in program.Identifiers.Concat(program.Directives))
                    if (word != name + "_ST" && word.StartsWith(name + "_", StringComparison.Ordinal)) normalized = false;
            }
            return sampled;
        }
    }
}
