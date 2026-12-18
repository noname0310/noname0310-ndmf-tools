using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Noname.AvatarTools.Analysis;
using UnityEngine;
using static Noname.AvatarTools.Materials.MaterialRowBindings;

namespace Noname.AvatarTools.Materials
{
    internal static partial class MaterialRowShader
    {
        // Use the same component map in the mesh writer, both shader paths
        // and the post-preprocessing check. The remaining lane is untouched.
        internal readonly struct ColorLanes
        {
            internal readonly int U, V, Id;
            internal readonly string Uv;
            internal string Member => Id == 2 ? ".b" : ".a";
            internal static readonly ColorLanes Default = new(0, 1, 3);

            internal ColorLanes(int u, int v, int id)
            {
                U = u; V = v; Id = id;
                Uv = "rgb"[u].ToString() + "rgb"[v];
            }
        }

        internal readonly struct Carrier
        {
            // A different constant on each row still leaves a free selector.
            // Reconstruct the original bits before executing authored code,
            // including passes that only consume the original color.
            private readonly int[] savedId, savedU, savedV;
            internal readonly ColorLanes Lanes;
            internal bool ColorUv => savedU != null;
            private readonly int shift;
            // The high bits select three original components. The low
            // bits always select the material, even for shared vertices.
            private readonly bool jointPalette;
            internal bool Packed => shift > 0;
            internal bool Restore => savedId != null;
            internal int Encode(int row, Color color)
            {
                if (!Packed) return row;
                int id = BitConverter.SingleToInt32Bits(color[Lanes.Id]);
                int index = Array.IndexOf(savedId, id);
                if (jointPalette)
                {
                    int u = BitConverter.SingleToInt32Bits(color[Lanes.U]);
                    int v = BitConverter.SingleToInt32Bits(color[Lanes.V]);
                    while (index >= 0 && (savedU[index] != u || savedV[index] != v))
                        index = Array.IndexOf(savedId, id, index + 1);
                }
                if (index < 0 || row < 0 || row >= 1 << shift || (index << shift) > 255)
                    throw new InvalidOperationException("invalid row or vertex color");
                return (index << shift) | row;
            }
            // Every vertex in a triangle has the same row but can have a
            // different original color. Unpack before interpolation.
            internal string Unpack => Packed ? Selector + " &= " + ((1 << shift) - 1) + "u;\n" : "";
            internal Carrier(float value) : this(new[] { BitConverter.SingleToInt32Bits(value) }) { }
            internal readonly int Channel;
            internal readonly bool RestoreUv;
            internal bool Separate => Channel != 0;
            internal Carrier(int[] values, int bits = 0, int[] u = null, int[] v = null, ColorLanes? palette = null)
            {
                savedId = values; Channel = 0; RestoreUv = u != null; shift = bits;
                savedU = u; savedV = v; jointPalette = palette.HasValue;
                Lanes = palette ?? ColorLanes.Default;
            }

            internal Carrier WithOriginalRg(int[] r, int[] g) => new(savedId, shift, r, g);
            internal Carrier(int channel, bool restoreUv)
            {
                if (channel < 1 || channel > 7) throw new ArgumentOutOfRangeException(nameof(channel));
                Channel = channel; RestoreUv = restoreUv; savedId = savedU = savedV = null;
                shift = 0; jointPalette = false; Lanes = ColorLanes.Default;
            }
            internal string Semantic => "TEXCOORD" + Channel;
            internal string InputType => RestoreUv ? "float3" : "float2";

            private const string ColorTable = Prefix + "VertexPalette";
            private bool HasColorTable => jointPalette && savedId.Length > 8;

            // The palette is indexed before interpolation. A single constant
            // lookup avoids a long comparison chain in the vertex prologue
            // and keeps the transport proof independent of palette size.
            internal void DeclarePalette(StringBuilder header)
            {
                if (!HasColorTable) return;
                header.Append("static const uint3 ").Append(ColorTable).Append("[").Append(savedId.Length).Append("] = {\n");
                for (int i = 0; i < savedId.Length; i++)
                {
                    if (i != 0) header.Append(",\n");
                    header.Append("uint3(0x").Append(unchecked((uint)savedU[i]).ToString("X8"))
                        .Append("u,0x").Append(unchecked((uint)savedV[i]).ToString("X8"))
                        .Append("u,0x").Append(unchecked((uint)savedId[i]).ToString("X8")).Append("u)");
                }
                header.Append("\n};\n");
            }

            internal string OriginalIdComponent(string row)
            {
                if (Packed) row = "((" + row + ") >> " + shift + "u)";
                if (HasColorTable) return "asfloat(" + ColorTable + "[" + row + "].z)";
                return Original(savedId, row);
            }

            internal string RestoreUvComponents(string variable, string selector)
            {
                if (!ColorUv) return "";
                if (jointPalette) selector = "((" + selector + ") >> " + shift + "u)";
                else if (Packed) selector = "((" + selector + ") & " + ((1 << shift) - 1) + "u)";
                if (HasColorTable) return variable + "." + Lanes.Uv + " = asfloat(" + ColorTable + "[" + selector + "].xy);\n";
                return variable + "." + Lanes.Uv + " = float2(" + Original(savedU, selector) + ", " + Original(savedV, selector) + ");\n";
            }

            private string Original(int[] values, string row)
            {
                var expr = new StringBuilder("asfloat(");
                int count = values.Length;
                // Keep the existing source (and its validation key) stable on
                // non-palette draws. Palette entries often share a channel.
                while (jointPalette && count > 1 && values[count - 2] == values[count - 1]) count--;
                for (int i = 0; i < count; i++)
                {
                    if (i + 1 < count) expr.Append(row).Append(" == ").Append(i).Append("u ? ");
                    expr.Append("0x").Append(unchecked((uint)values[i]).ToString("X8")).Append("u");
                    if (i + 1 < count) expr.Append(" : ");
                }
                return expr.Append(")").ToString();
            }
        }

        private sealed class Edits
        {
            private readonly List<(int Start, int End, string Value, Func<string, string> Expand)> edits = new();

            internal void Replace(PpToken first, PpToken last, string value) =>
                edits.Add((first.Offset, last.Offset + last.Length, value, null));
            internal void Insert(int position, string value) => edits.Add((position, position, value, null));

            // A texture expression can contain rewritten uniforms. Lower its
            // arguments once before replicating the read for each binding.
            // Intersecting (rather than nested) spans are ambiguous.
            internal void Expand(PpToken first, PpToken last, Func<string, string> expand) =>
                edits.Add((first.Offset, last.Offset + last.Length, null, expand));

            internal string Apply(string body)
            {
                if (edits.Count == 0) return body;
                var ordered = edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.End).ToArray();
                int index = ordered.Length - 1;
                var result = Emit(0, body.Length);
                if (index >= 0) throw new InvalidOperationException("program edit outside source");
                return result;

                string Emit(int pos, int end, int depth = 0)
                {
                    if (depth > 4) throw new InvalidOperationException("deeply nested texture expression");
                    var output = new StringBuilder(end - pos);
                    while (index >= 0)
                    {
                        var edit = ordered[index];
                        if (edit.Start >= end && (depth != 0 || edit.End != end)) break;
                        if (edit.Start < pos || edit.End > end)
                            throw new InvalidOperationException("overlapping program edits");
                        output.Append(body, pos, edit.Start - pos);
                        index--;
                        if (edit.Expand == null) output.Append(edit.Value);
                        else output.Append(edit.Expand(Emit(edit.Start, edit.End, depth + 1)));
                        pos = edit.End;
                    }
                    return output.Append(body, pos, end - pos).ToString();
                }
            }
        }

        private static (int Start, int End, int Body) Entry(MaterialProgramSource.Program program, string kind)
        {
            string name = program.Stages[kind];
            var tokens = program.Tokens;
            int start = -1;
            for (int i = 0; i < tokens.Length; i++)
                if (tokens[i].Text == name && program.At(i + 1) == "(")
                {
                    if (start >= 0) throw new InvalidOperationException("ambiguous entry point");
                    start = i + 1;
                }
            int end = program.Match(start);
            int body = end + (program.At(end + 1) == ":" ? 3 : 1);
            if (start < 0 || end < 0 || program.At(body) != "{" || program.Definitions.Contains(name))
                throw new InvalidOperationException("entry point definition unavailable");
            return (start, end, body);
        }

        // Use the same numeric semantic matching during discovery, rewriting
        // and validation. HLSL permits case variants and zero-padded indices.
        private static readonly ShaderInputQuery ColorInput = ShaderInputQuery.VertexStream("COLOR", 0);
        private static readonly ShaderInputQuery[] UvInputs = Enumerable.Range(0, 8)
            .Select(i => ShaderInputQuery.VertexStream("TEXCOORD", (uint)i)).ToArray();
        private static bool ColorSemantic(string s) => s != null && ColorInput.MatchesToken(s);
        private static bool UvSemantic(string s) => s != null && UvInputs[0].MatchesToken(s);

        private static string VertexInput(MaterialProgramSource.Program p, int start, int end, bool uv = false, bool fullColor = false)
        {
            bool Matches(string semantic) => uv ? UvSemantic(semantic) : ColorSemantic(semantic);
            bool Compatible(string type) => fullColor ? type == "float4" : Four(type) || uv && (type == "float2" || type == "float3" || type == "half2" || type == "half3");
            string result = null;
            void Found(string path)
            {
                if (result != null) throw new InvalidOperationException("multiple vertex field declarations");
                result = path;
            }
            int member = start + 1;
            while (member < end)
            {
                if (p.At(member) == "in" || p.At(member) == "struct") member++;
                if (p.At(member) == "out" || p.At(member) == "inout") throw new InvalidOperationException("complex vertex outputs");
                string type = p.At(member), variable = p.At(member + 1);
                int next = member + 2;
                if (p.At(next) == ":")
                {
                    if (Matches(p.At(next + 1)))
                    {
                        if (!Compatible(type)) throw new InvalidOperationException("unsupported input width");
                        Found(variable);
                    }
                    next += 2;
                }
                else if (type == "appdata_full" || type == "appdata_base" || type == "appdata_tan")
                {
                    if (uv) Found(variable + ".texcoord");
                    else if (type == "appdata_full")
                    {
                        if (fullColor) throw new InvalidOperationException("reduced precision color input");
                        Found(variable + ".color");
                    }
                }
                else
                {
                    bool found = false;
                    for (int i = 0; i < start; i++)
                    {
                        if (p.At(i) != "struct" || p.At(i + 1) != type || p.At(i + 2) != "{") continue;
                        int close = p.Match(i + 2, "{", "}");
                        if (found || close < 0) throw new InvalidOperationException("ambiguous vertex declaration");
                        found = true;
                        for (int j = i + 3; j < close; j++)
                            if (p.At(j) == ":" && Matches(p.At(j + 1)))
                            {
                                if (!Compatible(p.At(j - 2))) throw new InvalidOperationException("unsupported input width");
                                Found(variable + "." + p.At(j - 1));
                            }
                    }
                    if (!found) throw new InvalidOperationException("unresolved vertex input");
                }
                if (next < end && p.At(next) != ",") throw new InvalidOperationException("unsupported vertex parameter list");
                member = next + 1;
            }
            return result;
        }

        internal static bool DeclaresColor(MaterialProgramSource.Program program)
        {
            var vs = Entry(program, "vertex");
            return VertexInput(program, vs.Start, vs.End) != null;
        }

        private static bool Four(string type) => type == "float4" || type == "half4" || type == "fixed4";
        private static bool Number(string type) => type == "float" || type == "half" || type == "fixed";

        private static int Declare(MaterialProgramSource.Program program, MaterialDrawContract.Field field, Edits edits)
        {
            string name = field.Name;
            var t = program.Tokens;
            int depth = 0, declaration = -1;
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i].Text == "{") depth++;
                if (t[i].Text == "}") depth--;
                if (t[i].Text != name) continue;
                if (depth != 0)
                {
                    if (declaration < 0 || program.At(i - 1) == "." || Number(program.At(i - 1)) || Four(program.At(i - 1)))
                        throw new InvalidOperationException("aliased or scoped input " + name);
                    continue;
                }
                if (declaration >= 0 || program.At(i + 1) != ";" ||
                    !(field.Scalar ? Number(program.At(i - 1)) : Four(program.At(i - 1))))
                    throw new InvalidOperationException("unsupported declaration or initializer for " + name);
                int first = program.At(i - 2) == "uniform" ? i - 2 : i - 1;
                if (first > 0 && program.At(first - 1) != ";" && program.At(first - 1) != "}")
                    throw new InvalidOperationException("unsupported storage for " + name);
                edits.Replace(t[first], t[i - 1], "static " + t[i - 1].Text);
                declaration = i;
            }
            return declaration;
        }

        private static string Program(MaterialProgramSource.Program p, MaterialDrawContract plan,
            MaterialRowBindings rows, Carrier carrier, ISet<string> routed)
        {
            var edits = new Edits();
            var vs = Entry(p, "vertex"); var ps = Entry(p, "fragment");
            var init = new StringBuilder(); var psInit = new StringBuilder(); var vsValues = new StringBuilder();
            const string values = Prefix + "Values";
            bool needsId = false;
            var declarations = new StringBuilder();
            var t = p.Tokens;
            bool used = false;
            foreach (var field in plan.Fields)
            {
                if (p.Directives.Contains(field.Name)) throw new InvalidOperationException("preprocessor property " + field.Name);
                if (!p.Identifiers.Contains(field.Name)) continue;
                if (field.Texture)
                {
                    RouteTexture(p, rows.Textures[field.Name], edits, declarations); needsId = true;
                }
                else
                {
                    int position = Declare(p, field, edits);
                    if (position < 0 || position > Math.Min(vs.Start, ps.Start))
                        throw new InvalidOperationException("property declared after entry point");
                    init.Append(field.Name).Append(" = ").Append(rows.Value(field)).Append(";\n");
                    if (rows.PassValues)
                    {
                        vsValues.Append(rows.Channel(field, values)).Append(" = ").Append(field.Name).Append(";\n");
                        psInit.Append(field.Name).Append(" = ").Append(rows.Channel(field, values)).Append(";\n");
                    }
                    else
                    {
                        needsId = true;
                        psInit.Append(field.Name).Append(" = ").Append(rows.Value(field)).Append(";\n");
                    }
                }
                routed.Add(field.Name); used = true;
            }
            string color = carrier.Separate ? null : VertexInput(p, vs.Start, vs.End, fullColor: carrier.ColorUv);
            string uv = carrier.RestoreUv ? VertexInput(p, vs.Start, vs.End, true) : null;
            if (!used && color == null && uv == null) return p.Body;
            if (color != null && !carrier.Restore) throw new InvalidOperationException("vertex color must be preserved");
            if (p.Identifiers.Any(s => s.StartsWith(Prefix, StringComparison.Ordinal)) ||
                p.Directives.Any(s => s.StartsWith(Prefix, StringComparison.Ordinal)))
                throw new InvalidOperationException("shader row identifier collision");

            var vsArgs = new List<string>(); var psArgs = new List<string>();
            const string varying = Prefix + "Material";
            const string colorArg = Prefix + "Color";
            if (carrier.Separate) vsArgs.Add(carrier.InputType + " " + Incoming + " : " + carrier.Semantic);
            else if (color == null && (used || carrier.ColorUv)) vsArgs.Add("float4 " + colorArg + " : COLOR0");
            var occupied = new HashSet<string>(p.Identifiers, StringComparer.OrdinalIgnoreCase);
            occupied.UnionWith(p.Directives);
            void Pass(string type, string name)
            {
                string semantic = null;
                for (int i = 15; i > 0; i--)
                    if (occupied.Add("TEXCOORD" + i)) { semantic = "TEXCOORD" + i; break; }
                if (semantic == null) throw new InvalidOperationException("no free varying");
                string arg = "nointerpolation " + type + " " + name + " : " + semantic;
                vsArgs.Add("out " + arg); psArgs.Add(arg);
            }
            if (needsId) Pass("uint", varying);
            if (vsValues.Length > 0) Pass(rows.VaryingType, values);
            if (vsArgs.Count != 0) edits.Insert(t[vs.End].Offset, (vs.End == vs.Start + 1 ? "" : ", ") + string.Join(", ", vsArgs));
            if (psArgs.Count != 0) edits.Insert(t[ps.End].Offset, (ps.End == ps.Start + 1 ? "" : ", ") + string.Join(", ", psArgs));
            // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-struct
            // Each triangle has a single row. Pass the actual values when
            // they fit one flat varying, and only send an ID when necessary.
            string read = carrier.Separate ? "(uint)" + Incoming + ".x" : "(uint)round(saturate(" + (color ?? colorArg) + carrier.Lanes.Member + ") * 255.0)";
            string restore = uv == null ? "" : uv + ".xy = " +
                (carrier.ColorUv ? (color ?? colorArg) + "." + carrier.Lanes.Uv : Incoming + ".yz") + ";\n";
            if (color != null)
            {
                string identifier = used ? Selector : read;
                restore += carrier.RestoreUvComponents(color, identifier) + color + carrier.Lanes.Member + " = " + carrier.OriginalIdComponent(identifier) + ";\n";
            }
            if (!used)
            {
                // A shadow-only pass may read alpha without consuming any
                // routed property. It observes the same modified vertex stream.
                edits.Insert(t[vs.Body].Offset + 1, "\n" + restore);
                return edits.Apply(p.Body);
            }
            edits.Insert(t[vs.Body].Offset + 1, "\n" + Selector + " = " + read + ";\n" + restore + carrier.Unpack +
                (needsId ? varying + " = " + Selector + ";\n" : "") + init +
                (vsValues.Length > 0 ? values + " = 0;\n" + vsValues : ""));
            edits.Insert(t[ps.Body].Offset + 1, "\n" + (needsId ? Selector + " = " + varying + ";\n" : "") + psInit);
            carrier.DeclarePalette(declarations);
            return rows.Header() + declarations + "\n" + edits.Apply(p.Body);
        }

        internal static string Generate(MaterialProgramSource source, MaterialDrawContract plan, MaterialRowBindings rows, Carrier carrier,
            SamplerDispatch dispatch = null)
        {
            if (source.Issue != null) throw new InvalidOperationException(source.Issue);
            if (!source.Linked && plan.NeedsLinkedProof) throw new InvalidOperationException("draw requires expanded passes");
            if (source.Text.Contains(Prefix) || source.Layout.Properties < 0 || source.Layout.Programs.Any(b => b.Offset < source.Layout.Properties))
                throw new InvalidOperationException("unsupported shader properties or identifier collision");
            var routed = new HashSet<string>(StringComparer.Ordinal);
            string text = plan.CullFields.Count != 0 ? source.Culling.Rewrite(source.Text, plan) : source.Text;
            foreach (var p in source.Programs.OrderByDescending(p => p.Offset))
            {
                string face = plan.CullFields.Count != 0 ? source.Culling.ForPass(p, plan) : null;
                string program = source.Linked ? LinkedProgram(p, plan, rows, carrier, face, dispatch?.For(p)) :
                    Program(p, plan, rows, carrier, routed);
                text = text.Remove(p.Offset, p.Length).Insert(p.Offset, p.Prefix + "\n" + program + "\n" + p.Suffix);
            }
            if (!source.Linked && routed.Count != plan.Fields.Count) throw new InvalidOperationException("a material value has no explicit shader declaration");
            string properties = rows.Properties.ToString();
            if (plan.AdditionalToggle != null)
                properties += "\n[HideInInspector] " + plan.AdditionalToggle + " (\"Material toggle\", Float) = 1\n";
            return Finish(source, text, properties, "Rows");
        }

        private static string Finish(MaterialProgramSource source, string text, string properties, string family)
        {
            text = text.Insert(source.Layout.Properties, properties);
            using var hash = SHA256.Create();
            string key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 24);
            string name = source.ShaderName;
            if (name.IndexOfAny(new[] { '\r', '\n', '"', '\\' }) >= 0) throw new InvalidOperationException("unsupported shader name");
            return text.Remove(source.Layout.Name.Offset, source.Layout.Name.Length)
                .Insert(source.Layout.Name.Offset, "\"Hidden/ALTO/" + family + "/" + key + "/" + name + "\"");
        }
    }
}
