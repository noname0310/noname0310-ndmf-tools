using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    public sealed partial class AvatarMaterialAnalysis
    {
        /// <summary>
        /// True for explicit mip instructions whose LOD is fixed to zero for
        /// every reader. This can permit downsizing with a measured error
        /// budget. It never authorizes a new UV mapping or a changed sampler.
        /// </summary>
        public bool ReadsOnlyBaseLevel(Material material, string property)
        {
            if (Sampling(material,property) != TextureSampling.ExplicitMip) return false;
            return HasFixedBaseReads(material, property, Inputs.Samples(material.shader));
        }

        internal bool HasFixedBaseReads(Material material, string property, TextureSamplingAnalysis samples)
        {
            return samples != null && samples.BaseLevel(property, name =>
            {
                foreach (var renderer in Inputs.Uses.Materials[material])
                    if (!TryGetConstant(renderer,material,name,out float value) || value != 0) return false;
                return true;
            });
        }
    }

    internal sealed partial class TextureSamplingAnalysis
    {
        // Do not cache the answer by shader. Two materials using the same
        // source can request different LODs or have different animation inputs.
        internal bool BaseLevel(string texture, Func<string,bool> zero)
        {
            if (Reads(texture) != TextureSampling.ExplicitMip) return false;
            bool found = false;
            foreach (var program in programs)
                if (!program.BaseLevel(texture,zero,ref found)) return false;
            return found;
        }

        private sealed partial class Program
        {
            private readonly Dictionary<string, List<(PpToken Level, PpToken[] Code,int Index)>> levels = new();
            private readonly HashSet<string> opaqueLod = new(StringComparer.Ordinal);

            private static bool Zero(PpToken token)
            {
                if (token.Kind != PpTokenKind.Number) return false;
                string text = token.Text.TrimEnd('f','F','h','H','u','U');
                return text.Contains("0") && text.All(c => c == '0' || c == '.');
            }

            // Restrict a macro to one pure sampling call in every definition.
            // Both t.SampleLevel(s, uv, z) and tex2Dlod(t, float4(uv, 0, z))
            // must forward the same single scalar or literal. A computed
            // offset, a helper call, a conditional or a missing body vetoes it.
            private static int Scalar(PpToken[] tokens,int begin,int end,bool legacy)
            {
                if (legacy)
                {
                    if (end - begin < 6 || tokens[begin].Text != "float4" ||
                        tokens[begin+1].Text != "(" || tokens[end-1].Text != ")") return -1;
                    begin += 2;
                    end--;
                }
                if (begin >= end) return -1;
                if (legacy)
                {
                    if (end - begin < 3 || tokens[end-2].Text != ",") return -1;
                    begin = end-1;
                }
                if (end-begin != 1) return -1;
                return begin;
            }

            private static List<(int Start,int End)> Arguments(PpToken[] code,int open,int close)
            {
                var args = new List<(int,int)>();
                int start = open+1, depth = 0;
                for (int i = start; i < close; i++)
                {
                    if (code[i].Text == "(") depth++;
                    else if (code[i].Text == ")") depth--;
                    else if (code[i].Text == "," && depth == 0)
                    {
                        args.Add((start,i));
                        start = i+1;
                    }
                }
                args.Add((start,close));
                return args;
            }

            private void RecordLevel(PpToken[] code,int open,int end,bool method,int ordinal,string texture)
            {
                if (opaqueLod.Contains(texture)) return;
                if (!levels.TryGetValue(texture, out var uses))
                    levels.Add(texture,uses = new List<(PpToken,PpToken[],int)>());
                var args = Arguments(code,open,end);
                string op = code[open-1].Text;
                bool Record(int arg,bool legacy)
                {
                    if ((uint)arg >= args.Count) return false;
                    int index = Scalar(code,args[arg].Start,args[arg].End,legacy);
                    if (index < 0 || parameters.TryGetValue(code,out var defined) && defined.Contains(code[index].Text)) return false;
                    uses.Add((code[index],code,index));
                    return true;
                }
                if (method || op == "tex2Dlod" && !source.Definitions.Contains(op))
                {
                    if (!Record(method ? 2 : 1,!method)) opaqueLod.Add(texture);
                    return;
                }
                if (!macros.TryGetValue(op,out var choices)) { opaqueLod.Add(texture); return; }
                foreach (var choice in choices)
                {
                    var body = choice.Tokens;
                    var parameters = choice.Parameters;
                    if (parameters == null || parameters.Length != args.Count || body.Length < 8 ||
                        body[body.Length-1].Text != ")" || body.Any(t => t.Text == "##"))
                    { opaqueLod.Add(texture); return; }
                    bool legacy = body[0].Text == "tex2Dlod" && body[1].Text == "(" && body[2].Text == parameters[ordinal];
                    if (!legacy && !(body[0].Text == parameters[ordinal] && body[1].Text == "." &&
                        body[2].Text == "SampleLevel" && body[3].Text == "("))
                    { opaqueLod.Add(texture); return; }
                    var operands = Arguments(body,legacy ? 1 : 3, body.Length-1);
                    var last = operands[operands.Count-1];
                    int position = Scalar(body,last.Start,last.End,legacy);
                    int index = position >= 0 ? Array.IndexOf(parameters,body[position].Text) : -1;
                    if (position < 0 || operands.Count != (legacy ? 2 : 3) ||
                        index < 0 && !Zero(body[position]) ||
                        index >= 0 && (body.Count(t => t.Text == parameters[index]) != 1 || !Record(index,false)))
                    { opaqueLod.Add(texture); return; }
                    if (index < 0) uses.Add((body[position],body,position));
                }
            }

            internal bool BaseLevel(string texture,Func<string,bool> zero,ref bool found)
            {
                if (opaqueLod.Contains(texture)) return false;
                if (!levels.TryGetValue(texture,out var uses)) return true;
                foreach (var use in uses)
                {
                    found = true;
                    if (Zero(use.Level)) continue;
                    string name = use.Level.Text;
                    if (use.Level.Kind != PpTokenKind.Identifier || source.Directives.Contains(name) ||
                        names?.MayPasteName(name) == true || use.Code != source.Tokens) return false;
                    bool declared = false;
                    for (int i = 0; i < source.Tokens.Length; i++)
                    {
                        if (source.At(i) != name || uses.Any(u => u.Code == source.Tokens && u.Index == i)) continue;
                        if (source.At(i-1) != "float" && source.At(i-1) != "half") return false;
                        if (source.At(i+1) == ";")
                        {
                            if (!scalarProperties.Contains(name) || !zero(name) ||
                                source.At(i-2) == "static" || source.At(i-2) == "const") return false;
                        }
                        else if (source.At(i+1) != "=" || source.At(i+3) != ";" ||
                                 !Zero(source.Tokens[i+2]) || source.At(i-2) != "const" && source.At(i-2) != "static")
                            return false;
                        declared = true;
                    }
                    if (!declared) return false;
                }
                return true;
            }
        }
    }
}
