using System;
using System.Collections.Generic;
using System.IO;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    // Evidence against a processor's opt-in surface assumption, independent
    // of the complete sampling proof. Even an unsupported shader can expose
    // a Load, dimension read, metadata access or explicit mip in a known pass.
    // This information can veto a resize. It can never certify a replacement.
    internal sealed class TextureDimensionReads
    {
        private readonly HashSet<string> readers = new(StringComparer.Ordinal);
        private readonly HashSet<string> geometryInputs = new(StringComparer.Ordinal);
        internal bool GeometryUses(string name) => unparsed || geometryInputs.Contains(name);
        private static readonly string[] Metadata = { "_TexelSize", "_MipInfo", "_HDR", "_StreamingMipmaps" };

        private bool unparsed;
        internal bool Contains(string name) => unparsed || readers.Contains(name);
        internal TextureDimensionReads(string body) => Scan(body);

        internal TextureDimensionReads(MaterialProgramSource source, ShaderPropertyUsage shaders, Shader shader)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string text)
            {
                if (!string.IsNullOrEmpty(text) && seen.Add(text)) Scan(text);
            }
            foreach (var program in source.Programs) Add(program.Body);
            if (source.Issue == null) return;

            // Linked source can be unavailable for a generated shader, yet
            // Unity can still expose the individual pass programs.
            foreach (var record in shaders.GetPrograms(shader).Passes)
            {
                string body = shaders.PassSource(record.Pass);
                if (string.IsNullOrEmpty(body) || seen.Contains(body)) continue;
                Add(body);
                if (!body.Contains("#include")) continue;
                string path = ShaderPropertyUsage.PhysicalPath(AssetDatabase.GetAssetPath(record.Shader));
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    Add(ShaderSourceExpansion.Expand(body, Path.GetDirectoryName(path),
                        new HashSet<string>(), 0, retainUnresolvedIncludes: true));
                }
                catch (Exception e) when (e is PpException || e is InvalidOperationException ||
                    e is ArgumentException || e is IOException || e is UnauthorizedAccessException ||
                    e is NotSupportedException || e is OverflowException)
                {
                    // Keep the direct pass evidence, even if a nested include
                    // or extension is outside the expansion grammar.
                }
            }
            if (seen.Count == 0) Add(source.Text);
        }

        private static bool ReadsMip(string op) =>
            op == "tex2Dlod" || op == "tex2Dfetch" || op == "textureSize" ||
            op.StartsWith("texelFetch", StringComparison.Ordinal) ||
            op.StartsWith("textureQuery", StringComparison.Ordinal) ||
            op.StartsWith("textureLod", StringComparison.Ordinal) ||
            op.StartsWith("textureGather", StringComparison.Ordinal) ||
            op.StartsWith("texture", StringComparison.Ordinal) && op.EndsWith("Offset", StringComparison.Ordinal) ||
            op.StartsWith("LOAD_TEXTURE", StringComparison.Ordinal) ||
            op.StartsWith("SAMPLE_TEXTURE", StringComparison.Ordinal) && (op.Contains("_LOD") || op.Contains("_OFFSET"));

        // Texture2D.Sample and its gradient/bias forms have optional constant
        // offsets *in texels*. This also covers shaders hiding the call behind
        // a helper or macro when the complete proof could not resolve it.
        private static bool SensitiveMethod(string method, List<string> code, int open)
        {
            if (method == "Load" || method == "GetDimensions" || method == "SampleLevel" ||
                method.StartsWith("Gather", StringComparison.Ordinal) ||
                method.StartsWith("SampleCmp", StringComparison.Ordinal) ||
                method.StartsWith("CalculateLevelOfDetail", StringComparison.Ordinal)) return true;
            int arguments = method switch { "Sample" => 2, "SampleBias" => 3, "SampleGrad" => 4, _ => 0 };
            if (arguments == 0) return false;
            if (open >= code.Count || code[open] != "(") return true;
            for (int k = open + 1, depth = 1; k < code.Count; k++)
            {
                if (code[k] == "(") depth++;
                else if (code[k] == ")" && --depth == 0) return arguments != 1;
                else if (code[k] == "," && depth == 1 && --arguments <= 0) return true;
            }
            return true;
        }

        // Track evidence back through aliases and argument positions. This
        // deliberately unions overloads and preprocessor branches. Separate
        // function scopes keep a common argument like 't' local to its helper.
        private void Scan(string body)
        {
            List<string> code;
            try { code = PpLexer.Spellings(body); }
            catch (PpException) { unparsed = true; return; }
            int n = code.Count;
            string At(int at) => (uint)at < n ? code[at] : "";
            static bool Id(string name) => name.Length != 0 && PpLexer.IdentifierStart(name[0]);
            // A newline is whitespace inside a read, except when it ends a
            // preprocessor directive. Keep directive boundaries for macros.
            bool directive = false;
            int write = 0;
            for (int i = 0; i < n; i++)
            {
                string token = code[i];
                if (token == "#") directive = true;
                if (token == "\n")
                {
                    if (!directive) continue;
                    directive = false;
                }
                code[write++] = token;
            }
            if (write < n) code.RemoveRange(write, n - write);
            n = write;
            TextureGeometryUses.Collect(code, geometryInputs);
            var calls = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var sinks = new HashSet<string>(StringComparer.Ordinal);
            var scope = new Dictionary<string,string>(StringComparer.Ordinal);
            var frames = new Stack<(string op,int ordinal)>();
            string Symbol(string word) => scope.TryGetValue(word, out var formal) ? formal : word;
            void Link(string dst, string src)
            {
                if (!calls.TryGetValue(dst, out var list)) calls.Add(dst, list = new HashSet<string>());
                list.Add(src);
            }
            bool macro = false;
            int braces = 0;
            for (int i = 0; i < n; i++)
            {
                string word = code[i], next = At(i+1);
                if (word == "\n")
                {
                    if (macro) { scope.Clear(); frames.Clear(); macro = false; }
                    continue;
                }
                if (word == "{") { braces++; continue; }
                if (word == "}") { if (--braces <= 0) { scope.Clear(); braces = 0; } continue; }
                if (word == "(")
                {
                    string op = At(i-1);
                    if (Id(op) && (At(i-2) == "define" || braces == 0 && Id(At(i-2))))
                    {
                        // A definition ending in a body or a preprocessor line.
                        int end = i+1;
                        while (end < n && At(end) != ")" && At(end) != "(" && At(end) != ";") end++;
                        int begin = end + 1;
                        while (At(begin) == "\n") begin++;
                        if (end < n && At(end) == ")" && (At(i-2) == "define" || At(begin) == "{"))
                        {
                            macro = At(i-2) == "define";
                            scope.Clear();
                            int arg = 0;
                            for (int k = i+1; k <= end; k++)
                                if (At(k) == "," || k == end)
                                {
                                    if (Id(At(k-1))) scope[At(k-1)] = op + "/" + arg;
                                    arg++;
                                }
                            i = end;
                            continue;
                        }
                    }
                    frames.Push((Id(op) ? op : "", 0));
                    continue;
                }
                if (word == ")" && frames.Count != 0) { frames.Pop(); continue; }
                if (word == "," && frames.Count != 0)
                {
                    var f = frames.Pop();
                    frames.Push((f.op, f.ordinal+1));
                    continue;
                }
                if (!Id(word)) continue;
                int before = i - 1, after = i + 1;
                // Follow redundant parentheses but stop at a call boundary.
                while (At(before) == "(" && At(after) == ")" &&
                       (!Id(At(before - 1)) || At(before - 1) == "return" || At(before - 2) == "define"))
                {
                    before--;
                    after++;
                }
                if (At(after) == "[" || At(after) == "." && SensitiveMethod(At(after+1), code, after+2))
                    sinks.Add(Symbol(word));
                if (At(before) == "=" && Id(At(before-1)) && (At(after) == ";" || At(after) == ","))
                    Link(Symbol(At(before-1)), Symbol(word));
                if (At(i-1) == "define")
                {
                    if (Id(next)) Link(word, next);
                    else if (next == "(" && Id(At(i+2)) && At(i+3) == ")" && At(i+4) == "\n")
                        Link(word, At(i+2));
                }
                foreach (var suffix in Metadata)
                    if (word.EndsWith(suffix, StringComparison.Ordinal) &&
                        !(next == ";" && Id(At(i-1)) && At(i-1) != "return"))
                        sinks.Add(word.Substring(0,word.Length - suffix.Length));
                if (frames.Count == 0 || At(after) != "," && At(after) != ")" ||
                    At(before) != "(" && At(before) != ",") continue;
                var frame = frames.Peek();
                if (before < i - 1)
                {
                    int skip = i - 1 - before;
                    foreach (var outer in frames)
                        if (skip-- == 0) { frame = outer; break; }
                }
                if (frame.op.Length == 0) continue;
                if (frame.ordinal == 0 && ReadsMip(frame.op)) sinks.Add(Symbol(word));
                Link(frame.op + "/" + frame.ordinal, Symbol(word));
            }

            var queue = new Queue<string>(sinks);
            while (queue.Count > 0)
            {
                string node = queue.Dequeue();
                if (!calls.TryGetValue(node, out var args)) continue;
                foreach (string arg in args)
                    if (sinks.Add(arg)) queue.Enqueue(arg);
            }
            foreach (string name in sinks)
                if (!name.Contains("/")) readers.Add(name);
        }
    }
}
