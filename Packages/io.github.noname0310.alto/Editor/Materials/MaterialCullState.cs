using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    // Inspect the resolved pass list. A property may control Cull in a
    // subset of passes, or have a completely different use in another pass.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-Cull.html
    internal sealed class MaterialCullState
    {
        private sealed class Scope
        {
            internal string Cull;
            internal MaterialProgramSource.Program Program;
        }

        private readonly Dictionary<MaterialProgramSource.Program, string> passes = new();
        private readonly List<(int Begin, int End, string Property)> references = new();
        private readonly HashSet<string> otherStates = new(StringComparer.Ordinal);
        private readonly HashSet<string> stencil = new(StringComparer.Ordinal);
        private readonly bool eligible;

        internal MaterialCullState(MaterialProgramSource source)
        {
            if (source.Issue != null || !source.Linked) return;
            try { eligible = Inspect(source); }
            catch (PpException) { }
        }

        // Discard cannot undo stencil writes made by early stencil/depth
        // testing. Require all stencil operations to be immutable Keep.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-Stencil.html
        private bool Inspect(MaterialProgramSource source)
        {
            var tokens = PpLexer.Lex(source.Text, trackOffsets: true).Where(t => t.Kind != PpTokenKind.Newline).ToArray();
            string At(int i) => (uint)i < tokens.Length ? tokens[i].Text : "";
            var sub = new Scope();
            var scopes = new List<Scope>();
            Scope pass = null;
            int depth = 0, program = 0, stencilDepth = 0;
            bool inSub = false, seenSub = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (program < source.Programs.Count && tokens[i].Offset == source.Programs[program].Offset)
                {
                    if (pass == null || depth != 3 || pass.Program != null) return false;
                    var block = pass.Program = source.Programs[program++];
                    while (i + 1 < tokens.Length && tokens[i + 1].Offset < block.Offset + block.Length) i++;
                    continue;
                }
                string word = At(i).ToUpperInvariant();
                if (word == "{") { depth++; continue; }
                if (word == "}")
                {
                    if (depth == stencilDepth) stencilDepth = 0;
                    if (--depth == 2 && pass != null) pass = null;
                    if (depth == 1) inSub = false;
                    continue;
                }
                if (depth == 1 && word == "SUBSHADER")
                {
                    if (seenSub || At(i + 1) != "{") return false;
                    inSub = seenSub = true;
                    continue;
                }
                if (!inSub) continue;
                if (depth == 2 && word == "PASS")
                {
                    if (At(i + 1) != "{") return false;
                    scopes.Add(pass = new Scope());
                    continue;
                }
                if (word == "STENCIL" && At(i + 1) == "{") { stencilDepth = depth + 1; continue; }
                if (stencilDepth != 0 && depth == stencilDepth &&
                    word is "PASS" or "FAIL" or "ZFAIL" or "PASSFRONT" or "FAILFRONT" or "ZFAILFRONT" or
                            "PASSBACK" or "FAILBACK" or "ZFAILBACK")
                {
                    if (At(i + 1) == "[" && At(i + 3) == "]") stencil.Add(At(i + 2));
                    else if (!string.Equals(At(i + 1), "Keep", StringComparison.OrdinalIgnoreCase)) return false;
                }
                if (word == "CULL" && stencilDepth == 0)
                {
                    if (depth != (pass == null ? 2 : 3)) return false;
                    var scope = pass ?? sub;
                    if (scope.Cull != null) return false;
                    if (At(i + 1) == "[" && At(i + 3) == "]" && tokens[i + 2].Kind == PpTokenKind.Identifier)
                    {
                        scope.Cull = At(i + 2);
                        // ShaderLab accepts Cull[_Mode] as well as Cull [_Mode].
                        // Keep the replacement separated from the state keyword.
                        int begin = tokens[i].Offset + tokens[i].Length;
                        int end = tokens[i + 3].Offset + tokens[i + 3].Length;
                        if (end - begin < 4) return false;
                        references.Add((begin, end, scope.Cull));
                        i += 3;
                    }
                    else if (At(i + 1).ToUpperInvariant() is "FRONT" or "BACK" or "OFF") { scope.Cull = ""; i++; }
                    else return false;
                    continue;
                }
                if (word == "[")
                {
                    if (At(i + 2) != "]") return false;
                    otherStates.Add(At(i + 1));
                }
                if (word is "USEPASS" or "GRABPASS" or "CONSERVATIVE") return false;
            }
            if (depth != 0 || program != source.Programs.Count) return false;
            foreach (var scope in scopes)
            {
                if (scope.Program == null) return false;
                var property = scope.Cull ?? sub.Cull;
                if (!string.IsNullOrEmpty(property)) passes.Add(scope.Program, property);
            }
            return passes.Count != 0;
        }

        private static bool Mode(Material m, string name) => m.GetFloat(name) is 0f or 1f or 2f;

        internal bool CanRoute(string property, Material a, Material b, ISet<string> writers)
        {
            if (!eligible || otherStates.Contains(property) || !passes.ContainsValue(property) ||
                writers.Contains(property) || !Mode(a, property) || !Mode(b, property)) return false;
            foreach (string name in stencil)
            {
                int index = a.shader.FindPropertyIndex(name);
                if (index < 0 || writers.Contains(name) ||
                    (a.shader.GetPropertyFlags(index) & ShaderPropertyFlags.PerRendererData) != 0 ||
                    a.shader.GetPropertyType(index) is not (ShaderPropertyType.Float or ShaderPropertyType.Range) ||
                    a.GetFloat(name) != 0 || b.GetFloat(name) != 0) return false;
            }
            return true;
        }

        internal string ForPass(MaterialProgramSource.Program program, MaterialDrawContract plan) =>
            passes.TryGetValue(program, out var name) && plan.CullFields.Contains(name) ? name : null;

        internal string Rewrite(string text, MaterialDrawContract plan)
        {
            if (!eligible || !plan.CullFields.All(p => !otherStates.Contains(p) && passes.ContainsValue(p)))
                throw new InvalidOperationException("unresolved culling state");
            // Keep all program and property offsets valid until their own edits.
            var buffer = text.ToCharArray();
            foreach (var (begin, end, property) in references)
            {
                if (!plan.CullFields.Contains(property)) continue;
                for (int i = begin; i < end; i++) buffer[i] = i - begin < 4 ? " Off"[i - begin] : ' ';
            }
            return new string(buffer);
        }
    }
}
