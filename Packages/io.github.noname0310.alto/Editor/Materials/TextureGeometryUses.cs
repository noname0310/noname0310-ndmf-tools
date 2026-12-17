using System;
using System.Collections.Generic;
using System.IO;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    public sealed partial class AvatarMaterialAnalysis
    {
        /// <summary>
        /// Whether a vertex or other geometry stage may consume the resource.
        /// A positive result is a reason to avoid lossy image processing. A
        /// negative result is not a complete proof of fragment-only sampling.
        /// </summary>
        public bool HasGeometryTextureUse(Material material, string property)
        {
            if (material == null || material.shader == null || string.IsNullOrEmpty(property)) return true;
            return Inputs.TextureReads(material.shader).GeometryUses(property);
        }
    }

    // Union observed stage entry points, helper overloads and macro bodies
    // across compile-time branches. The same image can drive geometry on one
    // pass and ordinary shading on another. The former use takes precedence.
    internal static class TextureGeometryUses
    {
        private readonly struct Range
        {
            internal readonly int Begin, End;
            internal Range(int begin, int end) { Begin = begin; End = end; }
        }

        // A bare texture argument can be the key used to form its tiling
        // vector. The image and that vector have independent inputs.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
        private static uint ScaleOffsetArguments(List<string> words, int first, int end)
        {
            if (first >= end || words[first] != "(") return 0;
            int last = first+1;
            while (last+1 < end)
            {
                if (!PpLexer.IdentifierStart(words[last][0]) || words[last] == "_ST") return 0;
                if (words[last+1] == ")") break;
                if (words[last+1] != ",") return 0;
                last += 2;
            }
            if (last+1 >= end || last-first >= 64) return 0;
            uint mask = 0;
            for (int k = first+1; k <= last; k += 2)
            {
                bool named = false;
                for (int j = last+2; j < end; j++)
                {
                    if (words[j] != words[k]) continue;
                    if (words[j-1] == "##" || words[j-1] == "#" ||
                        j+2 >= end || words[j+1] != "##" || words[j+2] != "_ST" ||
                        j+3 < end && words[j+3] == "##")
                    {
                        named = false;
                        break;
                    }
                    named = true;
                }
                if (named) mask |= 1u << ((k-first-1)/2);
            }
            return mask;
        }

        // Engine includes stay in place during project-source expansion.
        // Inspect their definitions once per editor domain. A project
        // definition or an undefinition always supersedes this lookup.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-BuiltinIncludes.html
        private static readonly Lazy<Dictionary<string,uint>> Builtins = new(() =>
        {
            var table = new Dictionary<string,uint>(StringComparer.Ordinal);
            try
            {
                var path = Path.Combine(UnityEditor.EditorApplication.applicationContentsPath,
                    "CGIncludes", "UnityCG.cginc");
                var words = PpLexer.Spellings(File.ReadAllText(path));
                for (int i = 0; i+2 < words.Count; i++)
                {
                    if (words[i] != "#" || words[i+1] != "define") continue;
                    int end = i+3;
                    while (end < words.Count && words[end] != "\n") end++;
                    string key = words[i+2];
                    uint current = ScaleOffsetArguments(words, i+3, end);
                    table[key] = table.TryGetValue(key, out var previous) ? previous & current : current;
                    i = end;
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is PpException || e is ArgumentException || e is NotSupportedException)
            {
                table.Clear();
            }
            return table;
        });

        internal static void Collect(List<string> tokens, HashSet<string> destination)
        {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            int n = tokens.Count;
            string At(int i) => (uint)i < n ? tokens[i] : "";
            static bool Identifier(string word) => word.Length != 0 && PpLexer.IdentifierStart(word[0]);
            for (int i = 0; i < n; i++)
            {
                // A hull shader can dispatch its patch function without
                // mentioning that function in its body.
                // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/sm5-attributes-patchconstantfunc
                if (tokens[i] == "patchconstantfunc" && At(i+1) == "(")
                {
                    string target = At(i+2).Trim('"');
                    if (Identifier(target)) roots.Add(target);
                }
                if (tokens[i] != "#" || At(i+1) != "pragma") continue;
                string stage = At(i+2);
                if (stage == "vertex" || stage == "hull" || stage == "domain" || stage == "geometry")
                {
                    if (Identifier(At(i+3))) roots.Add(At(i+3));
                }
                else if (stage == "surface")
                {
                    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-SurfaceShaderTessellation.html
                    for (int j = i+3; j < n && tokens[j] != "\n"; j++)
                        if ((tokens[j] == "vertex" || tokens[j] == "tessellate") &&
                            At(j+1) == ":" && Identifier(At(j+2))) roots.Add(At(j+2));
                }
            }
            if (roots.Count == 0) return;

            var definitions = new Dictionary<string, List<Range>>(StringComparer.Ordinal);
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            void Define(string name, int a, int b, bool alias = false)
            {
                if (!Identifier(name) || a >= b) return;
                if (!definitions.TryGetValue(name, out var group)) definitions.Add(name, group = new List<Range>(1));
                group.Add(new Range(a,b));
                if (alias) aliases.Add(name);
            }
            var braces = new Stack<(string Name, int Begin)>();
            var parentheses = new Stack<int>();
            // Only definitions create call edges. In particular, treating
            // "if (...) {" as a definition makes every branch in every
            // stage reachable from any entry point containing a branch.
            string FunctionName(int at)
            {
                string word = At(at);
                if (!Identifier(word) || word == "if" || word == "for" || word == "while" ||
                    word == "switch" || word == "return") return "";
                // A statement macro inside a function can also be followed
                // by a block. Keep typed signatures in nested scopes since
                // namespaces and alternate preprocessor arms can nest.
                string prior = At(at-1);
                return braces.Count == 0 || Identifier(prior) || prior == ">" || prior == "::" ? word : "";
            }
            bool hasIncludes = false;
            var undefined = new HashSet<string>(StringComparer.Ordinal);
            int head = -1;
            for (int i = 0; i < n; i++)
            {
                switch (tokens[i])
                {
                    case "#":
                        int stop = i+1;
                        while (stop < n && tokens[stop] != "\n") stop++;
                        if (At(i+1) == "define") Define(At(i+2),i+3,stop,alias:true);
                        if (At(i+1) == "include" || At(i+1) == "include_with_pragmas") hasIncludes = true;
                        if (At(i+1) == "undef") undefined.Add(At(i+2));
                        i = stop;
                        break;
                    case "(":
                        parentheses.Push(i);
                        break;
                    case ")":
                        if (parentheses.Count > 0) head = parentheses.Pop() - 1;
                        break;
                    case "{":
                        // A return semantic may sit between ')' and '{'.
                        braces.Push((FunctionName(head),i+1));
                        head = -1;
                        break;
                    case "}":
                        if (braces.Count != 0)
                        {
                            var block = braces.Pop();
                            Define(block.Name,block.Begin,i);
                        }
                        head = -1;
                        break;
                    case ";":
                        head = -1;
                        break;
                    case "=":
                        // Global resource aliases can be declared outside a
                        // function, so the entry need only name the alias.
                        if (braces.Count == 0 && Identifier(At(i-1)))
                        {
                            int begin = i+1;
                            while (At(begin) == "(") begin++;
                            int end = begin + 1;
                            while (At(end) == ")") end++;
                            if (Identifier(At(begin)) && At(end) == ";")
                                Define(At(i-1),begin,begin+1,alias:true);
                        }
                        break;
                }
            }
            // Preprocessor alternatives may share a closing brace.
            foreach (var block in braces) Define(block.Name, block.Begin, n);

            var signatures = new Dictionary<string,uint>(StringComparer.Ordinal);
            bool OnlyScaleOffset(int index, string key)
            {
                if ((At(index-1) != "(" && At(index-1) != ",") ||
                    (At(index+1) != ")" && At(index+1) != ",") || definitions.ContainsKey(key))
                    return false;
                int ordinal = 0, nesting = 0;
                int open = index-1;
                for (; open > 0; open--)
                {
                    string token = At(open);
                    if (token == ";" || token == "{" || token == "}" || token == "#") return false;
                    if (token == ")") nesting++;
                    if (token == "," && nesting == 0) ordinal++;
                    if (token != "(") continue;
                    if (nesting == 0) break;
                    nesting--;
                }
                if (open <= 0 || ordinal >= 32 || At(open-2) == "." || At(open-2) == "::") return false;
                string callee = At(open-1);
                if (!signatures.TryGetValue(callee, out uint mask))
                {
                    // A direct sample in any definition keeps the texture live.
                    if (definitions.TryGetValue(callee, out var variants))
                    {
                        mask = uint.MaxValue;
                        foreach (var v in variants)
                            mask &= At(v.Begin-2) == "define" ? ScaleOffsetArguments(tokens,v.Begin,v.End) : 0;
                    }
                    else if (hasIncludes) Builtins.Value.TryGetValue(callee, out mask);
                    signatures.Add(callee,mask);
                }
                return (mask & (1u << ordinal)) != 0 && !undefined.Contains(callee) &&
                    !definitions.ContainsKey(key + "_ST");
            }

            var pending = new Queue<string>(roots);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (pending.Count != 0)
            {
                string name = pending.Dequeue();
                if (!seen.Add(name) || !definitions.TryGetValue(name, out var definitionsForName)) continue;
                foreach (var body in definitionsForName)
                    for (int i = body.Begin; i < body.End; i++)
                    {
                        string word = tokens[i];
                        if (!Identifier(word)) continue;
                        if (OnlyScaleOffset(i,word))
                        {
                            destination.Add(word + "_ST");
                            continue;
                        }
                        destination.Add(word);
                        if (seen.Contains(word) || !definitions.ContainsKey(word)) continue;
                        // Macros can pass a callable as an argument or expose
                        // a bare entry-point alias. A same-named local value
                        // in a different scope does not invoke a function.
                        string next = At(i+1);
                        if (aliases.Contains(word) || aliases.Contains(name) ||
                            next == "(" || next == ")" || next == "," || next == "<" || next == "#")
                            pending.Enqueue(word);
                    }
            }
        }
    }
}
