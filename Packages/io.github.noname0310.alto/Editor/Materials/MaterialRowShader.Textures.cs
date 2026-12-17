using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static Noname.AvatarTools.Materials.MaterialRowBindings;

namespace Noname.AvatarTools.Materials
{
    internal static partial class MaterialRowShader
    {
        private static int Arguments(MaterialProgramSource.Program p, int open)
        {
            int close = p.Match(open);
            if (close < 0) return -1;
            int count = 1, depth = 0;
            for (int j = open + 1; j < close; j++)
            {
                string word = p.At(j);
                if (word == "(" || word == "[") depth++;
                if (word == ")" || word == "]") depth--;
                if (depth == 0 && word == ",") count++;
            }
            return count;
        }

        private static void DeclareReader(StringBuilder output, Resource resource)
        {
            var symbols = new MaterialSampleSymbols(resource.Reader + "_", resource.PackedName, resource.ImageIndex);
            output.Append("Texture2D<float4> ").Append(symbols.Image)
                .Append(";\nSamplerState ").Append(symbols.Sampler).Append(";\n");
            // The proof policy is part of the generated source's cache key.
            output.Append("struct ").Append(resource.Reader).Append("_Type { uint ")
                .Append(resource.Decoder.RequiresSourceSampler ? "ownSampler" : "reserved").Append(";\n");
            {
                string body = resource.Decoder.EmitMethods(symbols);
                if (string.IsNullOrWhiteSpace(body) || body.Contains("#") || body.Contains("/*") || body.Contains("//"))
                    throw new InvalidOperationException("invalid decoder methods");
                int depth = 0;
                foreach (var token in Analysis.PpLexer.Lex(body))
                {
                    if (token.Text == "{") depth++;
                    if (token.Text == "}" && --depth < 0) throw new InvalidOperationException("unbalanced decoder body");
                }
                if (depth != 0) throw new InvalidOperationException("unbalanced decoder body");
                output.Append(body).Append('\n');
            }
            output.Append("};\nstatic ").Append(resource.Reader).Append("_Type ").Append(resource.Reader).Append(";\n");
        }

        private static void RouteTexture(MaterialProgramSource.Program p, Resource resource, Edits edits, StringBuilder declarations)
        {
            var tokens = p.Tokens;
            string name = resource.Name, sampler = "sampler" + name;
            if (p.Directives.Contains(sampler) || p.Identifiers.Concat(p.Directives).Any(resource.Derived))
                throw new InvalidOperationException("derived texture property " + name);
            int declarationEnd = -1, firstUse = int.MaxValue;
            bool declared = false, samplerDeclared = false, combined = false;
            var methods = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < tokens.Length; i++)
            {
                if (p.At(i) == sampler)
                {
                    if (p.At(i - 1) == "SamplerState" && p.At(i + 1) == ";")
                    {
                        if (samplerDeclared) throw new InvalidOperationException("multiple sampler declarations");
                        declarationEnd = Math.Max(declarationEnd, i + 1); samplerDeclared = true;
                    }
                    else if (p.At(i - 4) != name || p.At(i - 3) != "." || p.At(i - 1) != "(")
                        throw new InvalidOperationException("shared or aliased sampler " + name);
                    continue;
                }
                if (p.At(i) != name) continue;
                if (p.At(i + 1) == ";" && (p.At(i - 1) == "Texture2D" || p.At(i - 1) == "sampler2D" ||
                    p.At(i - 1) == ">" && p.At(i - 2) == "float4" && p.At(i - 3) == "<" && p.At(i - 4) == "Texture2D"))
                {
                    if (declared) throw new InvalidOperationException("multiple texture declarations");
                    declarationEnd = Math.Max(declarationEnd, i + 1); declared = true;
                    combined = p.At(i - 1) == "sampler2D"; continue;
                }
                firstUse = Math.Min(i, firstUse);
                string op;
                int begin, open, prefixEnd;
                if (combined && p.At(i - 1) == "(" && p.At(i + 1) == ",")
                {
                    op = p.At(i - 2); begin = i - 2; open = i - 1; prefixEnd = i + 1;
                    if (op != "tex2D" && op != "tex2Dlod" && op != "tex2Dgrad" && op != "tex2Dbias")
                        throw new InvalidOperationException("unsupported combined sampler read " + name);
                }
                else if (!combined && p.At(i + 1) == "." && p.At(i + 3) == "(")
                {
                    op = p.At(i + 2); begin = i; open = i + 3; prefixEnd = open;
                    if (op != "Load")
                    {
                        if (p.At(i + 4) != sampler || p.At(i + 5) != "," || !samplerDeclared)
                            throw new InvalidOperationException("independent sampler state " + name);
                        prefixEnd = i + 5;
                    }
                }
                else throw new InvalidOperationException("unknown texture access " + name);
                int arguments = op switch
                {
                    "Load" => 1,
                    "Sample" or "tex2D" or "tex2Dlod" or "tex2Dbias" => 2,
                    "SampleLevel" or "SampleBias" => 3,
                    "SampleGrad" or "tex2Dgrad" => 4,
                    _ => -1
                };
                if (arguments < 0 || arguments != Arguments(p, open) || p.Definitions.Contains(op))
                    throw new InvalidOperationException("unsupported sampling overload " + name);
                if (resource.NeedsSampler && op == "Load")
                    throw new InvalidOperationException("decoder requires original sampler");
                if (resource.HasDefault && op == "Load")
                    throw new InvalidOperationException("texel load from an implicit default texture");
                methods.Add(op);
                edits.Replace(tokens[begin], tokens[prefixEnd], Prefix + op + name + "(");
            }
            if (!declared || declarationEnd >= firstUse || methods.Count == 0)
                throw new InvalidOperationException("incomplete texture access " + name);
            var helpers = new StringBuilder("\n");
            foreach (var page in resource.Encodings) DeclareReader(declarations, page);
            for (int row = resource.FirstNewBinding; row < resource.Images.Length; row++)
            {
                if (resource.Encoded(row)) continue;
                string id = resource.Binding(row);
                helpers.Append(combined ? "sampler2D " : "Texture2D ").Append(id).Append(";\n");
                if (!combined && samplerDeclared && resource.OwnsSampler(row))
                    helpers.Append("SamplerState ").Append(resource.Sampler(row)).Append(";\n");
            }
            foreach (string op in methods.OrderBy(n => n, StringComparer.Ordinal))
            {
                bool uv4 = op == "tex2Dlod" || op == "tex2Dbias";
                bool gradient = op == "SampleGrad" || op == "tex2Dgrad";
                bool level = op == "SampleLevel" || op == "SampleBias";
                string parameters = (op == "Load" ? "int3" : uv4 ? "float4" : "float2") + " uv" +
                    (gradient ? ", float2 dx, float2 dy" : level ? ", float level" : "");
                helpers.Append("float4 ").Append(Prefix).Append(op).Append(name).Append("(").Append(parameters).Append(") {\n");
                string Sample(int row)
                {
                    string id = resource.Binding(row);
                    string extra = gradient ? ", dx, dy" : level ? ", level" : "";
                    if (resource.Encoded(row))
                    {
                        if (op == "Load") return resource.Page(row).Reader + ".Load(uv)";
                        string call = op switch { "tex2D" => "Sample", "tex2Dlod" => "SampleLevel",
                            "tex2Dgrad" => "SampleGrad", "tex2Dbias" => "SampleBias", _ => op };
                        return resource.Page(row).Reader + "." + call + "(" + resource.Sampler(row) + ", uv.xy" +
                            extra + (uv4 ? ", uv.w" : "") + ")";
                    }
                    if (combined) return op + "(" + id + ", uv" + extra + ")";
                    if (op == "Load") return id + ".Load(uv)";
                    string method = op switch { "tex2D" => "Sample", "tex2Dlod" => "SampleLevel",
                        "tex2Dgrad" => "SampleGrad", "tex2Dbias" => "SampleBias", _ => op };
                    return id + "." + method + "(" + resource.Sampler(row) + ", uv" + extra + (uv4 ? ", uv.w" : "") + ")";
                }
                // Preserve implicit LOD and the derivatives of the *actual*
                // sample coordinates. Hoisting a gradient out of an arbitrary
                // expression, or taking it on only one side of a branch, is
                // not a valid transformation. Explicit fetches can branch.
                bool implicitLod = op == "Sample" || op == "tex2D" || op == "SampleBias" || op == "tex2Dbias";
                if (resource.SingleRead) helpers.Append("return ").Append(Sample(0)).Append(";\n");
                else if (implicitLod)
                {
                    helpers.Append("float4 result = ").Append(Sample(0)).Append(";\n");
                    for (int row = 1; row < resource.Images.Length; row++)
                        helpers.Append("result = (").Append(resource.ImageIndex).Append(" == ").Append(row).Append("u) ? ")
                            .Append(Sample(row)).Append(" : result;\n");
                    helpers.Append("return result;\n");
                }
                else
                {
                    for (int row = 0; row < resource.Images.Length - 1; row++)
                        helpers.Append("[branch] if (").Append(resource.ImageIndex).Append(" == ").Append(row).Append("u) return ")
                            .Append(Sample(row)).Append(";\n");
                    helpers.Append("return ").Append(Sample(resource.Images.Length - 1)).Append(";\n");
                }
                helpers.Append("}\n");
            }
            edits.Insert(tokens[declarationEnd].Offset + 1, helpers.ToString());
        }
    }
}
