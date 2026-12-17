using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    /// <summary>Capabilities of a texture input in the final shader source.</summary>
    public enum TextureSampling
    {
        Unknown,
        Filtered,
        ExplicitMip
    }

    /// <summary>Union of physical texture components observable by a shader input.</summary>
    [Flags]
    public enum TextureChannels { None = 0, Red = 1, Green = 2, Blue = 4, Alpha = 8, Rgb = 7, All = 15 }

    public sealed partial class AvatarMaterialAnalysis
    {
        /// <summary>
        /// Only ordinary filtered coordinates permit changing dimensions.
        /// Explicit mip users can share storage at the original resolution.
        /// Integer loads, dimensions, unresolved consumers and layouts stay unknown.
        /// </summary>
        public TextureSampling Sampling(Material material, string property)
        {
            if (IsProtected(material) || string.IsNullOrEmpty(property)) return TextureSampling.Unknown;
            var shader = material.shader;
            int index = shader.FindPropertyIndex(property);
            if (index < 0 || shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
                shader.GetPropertyTextureDimension(index) != TextureDimension.Tex2D ||
                (shader.GetPropertyFlags(index) & ShaderPropertyFlags.PerRendererData) != 0)
                return TextureSampling.Unknown;
            return Inputs.Samples(shader).Reads(property);
        }

        /// <summary>
        /// Returns all channels when a pass, fallback, data interpretation or
        /// dynamic binding could make the other components observable.
        /// </summary>
        public TextureChannels SampledChannels(Material material, string property)
        {
            if (Sampling(material, property) == TextureSampling.Unknown || MayChangeTexture(material, property) ||
                MayControlRenderState(material, property) || MayUseForFallback(material, property))
                return TextureChannels.All;
            var shader = material.shader;
            var flags = shader.GetPropertyFlags(shader.FindPropertyIndex(property));
            if ((flags & (ShaderPropertyFlags.Normal | ShaderPropertyFlags.MainTexture)) != 0) return TextureChannels.All;
            return Inputs.Samples(shader).Channels(property);
        }
    }

    // Follow a texture parameter through *all* definitions of each function macro.
    // An unknown branch wins. No assumption about the artist's macro names is made.
    // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-to-sample
    // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-to-load
    internal sealed partial class TextureSamplingAnalysis
    {
        [Flags]
        private enum Access
        {
            None = 0, Implicit = 1, Explicit = 2, Unsafe = 4, Declaration = 8, Transformed = 16,
            Red = 32, Green = 64, Blue = 128, Alpha = 256,
            AllChannels = Red | Green | Blue | Alpha
        }
        private sealed partial class Program
        {
            private readonly MaterialProgramSource.Program source;
            private readonly Dictionary<string, List<MaterialProgramSource.Program.Macro>> macros = new(StringComparer.Ordinal);
            private readonly Dictionary<(string Resource,string Operation,int Arity,int Parameter),Access> cache = new();
            private readonly HashSet<string> scalarProperties;
            private readonly ShaderPropertyUsage.Proof names;
            private readonly bool incomplete;
            private readonly bool engineTextureTransform;
            private readonly Dictionary<PpToken[],string[]> parameters = new();
            internal Program(MaterialProgramSource.Program source, HashSet<string> scalarProperties,
                ShaderPropertyUsage.Proof names)
            {
                this.source = source;
                this.scalarProperties = scalarProperties;
                this.names = names;
                string engine = Path.GetFullPath(Path.Combine(EditorApplication.applicationContentsPath, "CGIncludes"));
                foreach (string include in source.Includes)
                {
                    string relative = include.Trim('"');
                    if (relative.Contains("..") || Path.IsPathRooted(relative)) { incomplete = true; continue; }
                    if (File.Exists(Path.Combine(engine, relative))) continue;
                    // ShaderSourceExpansion has expanded every resolvable
                    // project include. An absent optional package cannot
                    // contribute a consumer to a compiling shader variant.
                    if (!relative.StartsWith("Packages/", StringComparison.Ordinal) ||
                        ShaderPropertyUsage.PhysicalPath(relative) != null) incomplete = true;
                }
                engineTextureTransform = StandardTextureTransform();
                foreach (var macro in source.Macros)
                {
                    if (!macros.TryGetValue(macro.Name, out var list))
                        macros.Add(macro.Name, list = new List<MaterialProgramSource.Program.Macro>());
                    list.Add(macro);
                    if (macro.Parameters != null && macro.Tokens.Length != 0)
                        parameters[macro.Tokens] = macro.Parameters;
                }
            }

            // UnityCG's TRANSFORM_TEX(uv, property) reads property_ST, not
            // the texture. Project includes have already been expanded.
            // Only accept direct calls with no competing definition, local
            // overload, include guard override or synthesized identifier.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-VertexFragmentShaderExamples.html
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
            private bool StandardTextureTransform()
            {
                const string op = "TRANSFORM_TEX";
                if (!source.Identifiers.Contains(op) || !source.Includes.Contains("\"UnityCG.cginc\"") ||
                    source.Directives.Contains(op) || source.Definitions.Contains("UNITY_CG_INCLUDED") ||
                    names?.MayPasteName(op) == true) return false;
                for (int i = 0; i < source.Tokens.Length; i++)
                {
                    if (source.At(i) != op) continue;
                    if (source.At(i + 1) != "(" || source.At(i - 1) == "." || source.At(i - 1) == "::" ||
                        i > 0 && source.Tokens[i - 1].Kind == PpTokenKind.Identifier && source.At(i - 1) != "return")
                        return false;
                    int close = source.Match(i + 1);
                    if (close < 0 || source.At(close + 1) == "{" || source.At(close + 1) == ":") return false;
                }
                return true;
            }

            internal Access Reads(string name)
            {
                if (incomplete || source.Definitions.Contains(name)) return Access.Unsafe;
                foreach (string suffix in Metadata)
                    if (source.Identifiers.Contains(name + suffix) || source.Directives.Contains(name + suffix))
                        return Access.Unsafe;
                if (!source.Identifiers.Contains(name) && !source.Directives.Contains(name)) return Access.None;
                Access result = Access.None;
                foreach (var expression in source.Expressions(name)) result |= Parse(expression, name, 0, name);
                return (result & Access.Declaration) != 0 ? result : Access.Unsafe;
            }

            private bool StandardMethod(string op, int arguments)
            {
                if (!source.Definitions.Contains(op)) return true;
                // Some optional libraries temporarily redirect Sample to
                // SampleLevel(..., 0). No other replacement is transparent.
                if (op != "Sample" || arguments != 2 || source.Definitions.Contains("SampleLevel") ||
                    !macros.TryGetValue(op, out var choices)) return false;
                foreach (var macro in choices)
                {
                    var code = macro.Tokens;
                    var args = macro.Parameters;
                    if (args == null || args.Length != 2 || code.Length != 8 || code[0].Text != "SampleLevel" ||
                        code[1].Text != "(" || code[2].Text != args[0] || code[3].Text != "," || code[4].Text != args[1] ||
                        code[5].Text != "," || code[6].Text != "0" || code[7].Text != ")") return false;
                }
                return true;
            }

            private Access Expand(string op, int count, int depth, string resource, int ordinal = 0)
            {
                if (depth > 12 || (uint)ordinal >= count || !macros.TryGetValue(op, out var choices)) return Access.Unsafe;
                var key = (resource, op, count, ordinal);
                if (cache.TryGetValue(key, out var known)) return known;
                // Fail closed for a recursive definition.
                cache.Add(key, Access.Unsafe);
                Access result = Access.None;
                foreach (var choice in choices)
                {
                    if (choice.Parameters == null || choice.Parameters.Length != count) return Access.Unsafe;
                    var access = Parse(choice.Tokens, choice.Parameters[ordinal], depth + 1, resource);
                    if (access == Access.None || (access & Access.Unsafe) != 0) return Access.Unsafe;
                    result |= access;
                }
                cache[key] = result;
                return result;
            }

            // A numeric property derived from a literal texture argument is
            // a separate input. Never infer this for a paste chain, a macro
            // parameter, an engine size uniform or an unknown declaration.
            private bool SeparateValue(string resource, string suffix)
            {
                if (suffix == "_TexelSize" || suffix == "_HDR" || suffix == "_MipInfo" ||
                    suffix == "_StreamingMipmaps" || string.IsNullOrEmpty(suffix)) return false;
                if (resource == null) return false;
                string property = resource + suffix;
                return !source.Definitions.Contains(property) &&
                    (suffix == "_ST" || scalarProperties.Contains(property));
            }

            // The sampling contract is weaker than the draw rewrite proof.
            // We keep the original function and track all possible reads of
            // its texture argument. Side effects are never duplicated here.
            // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-function-syntax
            private Access Function(string op, int depth, int ordinal)
            {
                if (depth > 12 || string.IsNullOrEmpty(op) || !source.Identifiers.Contains(op) ||
                    names?.MayPasteName(op) == true) return Access.Unsafe;
                var key = ((string)null, op, -1, ordinal);
                if (cache.TryGetValue(key, out var known)) return known;
                cache.Add(key, Access.Unsafe);
                string At(int index) => source.At(index);
                Access combined = Access.None;
                if (source.Macros.Any(m => m.Tokens.Any(t => t.Text == op) && m.Tokens.Any(t => t.Text == "{")))
                    return Access.Unsafe;
                for (int i = 0; i < source.Tokens.Length; i++)
                {
                    if (At(i) != op) continue;
                    if (At(i + 1) != "(" || At(i - 1) == "." || At(i - 1) == "::") return Access.Unsafe;
                    int close = source.Match(i + 1);
                    if (close < 0) return Access.Unsafe;
                    if (At(close + 1) != "{")
                    {
                        // A return semantic can hide the start of an overload
                        // body. A macro in that position can supply the entire
                        // body. Neither is an ordinary call or prototype.
                        if (At(close + 1) == ":" && At(close + 3) == "{" ||
                            ShaderInputProgram.IsNumericType(At(i - 1)) && At(close + 1) != ";")
                            return Access.Unsafe;
                        continue;
                    }
                    if (!ShaderInputProgram.IsNumericType(At(i - 1))) return Access.Unsafe;
                    string argument;
                    int p = i + 2;
                    // A declaration macro can introduce an extra parameter.
                    // Require an ordinary scalar/vector/sampler prefix before
                    // aligning the resource with its formal parameter.
                    bool OrdinaryValue()
                    {
                        if (At(p) == "in") p++;
                        if (At(p) == "const") p++;
                        if (p + 1 >= close || !ShaderInputProgram.IsNumericType(At(p)) && At(p) != "SamplerState" ||
                            source.Definitions.Contains(At(p)) || source.Definitions.Contains(At(p + 1)) ||
                            source.Tokens[p + 1].Kind != PpTokenKind.Identifier) return false;
                        p += 2;
                        return true;
                    }
                    for (int slot = 0; slot < ordinal; slot++)
                    {
                        if (!OrdinaryValue() || At(p) != ",") return Access.Unsafe;
                        p++;
                    }
                    if (At(p) == "in") p++;
                    if ((At(p) == "Texture2D" || At(p) == "sampler2D") && !source.Definitions.Contains(At(p)))
                    {
                        argument = At(p + 1);
                        p += 2;
                    }
                    else if (At(p + 1) == "(" && At(p + 3) == ")" &&
                             Expand(At(p), 1, depth + 1, null) == Access.Declaration)
                    {
                        argument = At(p + 2);
                        p += 4;
                    }
                    else return Access.Unsafe;
                    if (p > close || p != close && At(p) != ",") return Access.Unsafe;
                    // A prior argument may expand into a comma-separated
                    // list. Only a unique texture formal can prove that the
                    // analysis still refers to this resource after expansion.
                    if (ordinal != 0)
                        while (p < close)
                        {
                            if (At(p) != ",") return Access.Unsafe;
                            p++;
                            if (!OrdinaryValue()) return Access.Unsafe;
                        }
                    int start = close + 2;
                    int last = source.Match(close + 1, "{", "}");
                    if (last <= start || last - start > 65536) return Access.Unsafe;
                    // Expanded includes can contain the same guarded function
                    // more than once. Check every definition and overload.
                    if (string.IsNullOrEmpty(argument) || !PpLexer.IdentifierStart(argument[0]) ||
                        source.Definitions.Contains(argument) || names?.MayPasteName(argument) == true ||
                        source.Expressions(argument).Skip(1).Any())
                        return Access.Unsafe;
                    var body = new PpToken[last - start];
                    Array.Copy(source.Tokens, start, body, 0, body.Length);
                    var result = Parse(body, argument, depth + 1, null);
                    if ((result & (Access.Implicit | Access.Explicit)) == 0 ||
                        (result & (Access.Declaration | Access.Unsafe)) != 0)
                        return Access.Unsafe;
                    combined |= result;
                }
                if (combined == Access.None) return Access.Unsafe;
                // The helper may compute a different result channel than it
                // reads. A swizzle on the call cannot narrow its read set.
                return cache[key] = combined | Access.Transformed;
            }

            private Access Swizzle(string word)
            {
                if (word == null || word.Length < 1 || word.Length > 4 || source.Definitions.Contains(word)) return Access.AllChannels;
                Access mask = Access.None;
                foreach (var c in word)
                {
                    switch (c)
                    {
                        case 'x': case 'r': mask |= Access.Red; break;
                        case 'y': case 'g': mask |= Access.Green; break;
                        case 'z': case 'b': mask |= Access.Blue; break;
                        case 'w': case 'a': mask |= Access.Alpha; break;
                        default: return Access.AllChannels;
                    }
                }
                return mask;
            }

            private Access Parse(PpToken[] code, string name, int depth, string resource)
            {
                string At(int i) => (uint)i < code.Length ? code[i].Text : "";
                bool IsParameter(string word) => parameters.TryGetValue(code, out var ids) && ids.Contains(word);
                Access result = Access.None;
                for (int i = 0; i < code.Length; i++)
                {
                    if (At(i) != name) continue;
                    if (depth > 0 && At(i - 1) == "##" && At(i - 2) == "sampler" &&
                        !IsParameter("sampler") && At(i - 3) != "##" && At(i + 1) != "##")
                        continue;
                    if (depth > 0 && At(i + 1) == "##" && At(i - 1) != "##" && At(i + 3) != "##" &&
                        !IsParameter(At(i + 2)) && SeparateValue(resource, At(i + 2))) continue;
                    if ((At(i + 1) == ";" || depth != 0 && i + 1 == code.Length) &&
                        (At(i - 1) == "Texture2D" || At(i - 1) == "sampler2D" ||
                         At(i - 1) == ">" && At(i - 2) == "float4" && At(i - 3) == "<" && At(i - 4) == "Texture2D"))
                    { result |= Access.Declaration; continue; }
                    bool method = At(i + 1) == "." && At(i + 3) == "(";
                    int open = i + 3, ordinal = 0;
                    if (!method && !MaterialProgramSource.Program.TextureArgument(code, i, out open, out ordinal))
                        return Access.Unsafe;
                    var op = At(open - 1);
                    if (IsParameter(op) || !method && (At(open - 2) == "." || At(open - 2) == "::"))
                        return Access.Unsafe;
                    int count = 1, nesting = 1, end = open;
                    for (int j = open + 1; j < code.Length && nesting > 0; j++)
                    {
                        if (At(j) == "(") nesting++;
                        else if (At(j) == ")") { nesting--; end = j; }
                        else if (At(j) == "," && nesting == 1) count++;
                    }
                    if (nesting != 0) return Access.Unsafe;
                    if (!method && op == "TRANSFORM_TEX" && engineTextureTransform &&
                        depth == 0 && ordinal == 1 && count == 2 && i == end - 1 &&
                        source.Identifiers.Contains(name + "_ST") && SeparateValue(name, "_ST")) continue;
                    Access use;
                    if (!method && source.Definitions.Contains(op)) use = Expand(op, count, depth, resource, ordinal);
                    else if (!method && ordinal != 0) use = Function(op, depth, ordinal);
                    else if (StandardMethod(op, count) &&
                             (method && (op == "Sample" && count == 2 || op == "SampleGrad" && count == 4 ||
                              op == "SampleBias" && count == 3) ||
                              !method && (op == "tex2D" && (count == 2 || count == 4) ||
                              op == "tex2Dgrad" && count == 4 || op == "tex2Dbias" && count == 2)))
                        use = Access.Implicit | Access.AllChannels;
                    else if (!source.Definitions.Contains(op) && (method && op == "SampleLevel" && count == 3 ||
                             !method && op == "tex2Dlod" && count == 2))
                        use = Access.Explicit | Access.AllChannels;
                    else if (!method) use = Function(op, depth, ordinal);
                    else return Access.Unsafe;

                    if (depth == 0 && (use & Access.Explicit) != 0)
                        RecordLevel(code, open, end, method, ordinal, name);

                    // A caller's swizzle constrains only a macro that returns
                    // the texture vector unchanged in every definition. For a
                    // transformed result keep every lane consumed internally.
                    if ((use & (Access.Explicit | Access.Implicit)) != 0)
                    {
                        if ((use & Access.Transformed) == 0 && At(end + 1) == "." && At(end + 3) != "##")
                        {
                            string fields = At(end + 2);
                            // A parameter named "r" is not a literal swizzle.
                            if (!parameters.TryGetValue(code, out var args) || !args.Contains(fields))
                                use = (use & ~Access.AllChannels) | Swizzle(fields);
                        }
                        if ((method ? i : open - 1) != 0 || end + 1 != code.Length)
                            use |= Access.Transformed;
                    }
                    result |= use;
                }
                return result;
            }
        }

        private static readonly string[] Metadata = { "_TexelSize", "_HDR", "_MipInfo", "_StreamingMipmaps" };
        private readonly Program[] programs;
        private readonly Dictionary<string, TextureSampling> results = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TextureChannels> masks = new(StringComparer.Ordinal);

        internal TextureChannels Channels(string name) =>
            Reads(name) != TextureSampling.Unknown && masks.TryGetValue(name, out var v) && v != TextureChannels.None
                ? v : TextureChannels.All;
        private readonly ShaderPropertyUsage.Proof names;
        internal TextureSamplingAnalysis(MaterialProgramSource source, ShaderPropertyUsage.Proof names = null,
            Shader shader = null)
        {
            this.names = names;
            if (source.Issue != null || names?.UnknownTokens == true) return;
            var values = new HashSet<string>(StringComparer.Ordinal);
            if (shader != null)
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                {
                    var type = shader.GetPropertyType(i);
                    if (type == ShaderPropertyType.Float || type == ShaderPropertyType.Range ||
                        type == ShaderPropertyType.Color || type == ShaderPropertyType.Vector ||
                        type == ShaderPropertyType.Int)
                        values.Add(shader.GetPropertyName(i));
                }
            programs = source.Programs.Select(program => new Program(program, values, names)).ToArray();
        }

        internal TextureSampling Reads(string name)
        {
            if (programs == null) return TextureSampling.Unknown;
            if (results.TryGetValue(name, out var value)) return value;
            // Imported includes can construct a metadata read without the
            // full identifier ever appearing in the source.
            if (names != null && (names.MayPasteName(name) || Metadata.Any(s => names.MayPasteName(name + s))))
                return results[name] = TextureSampling.Unknown;
            Access access = Access.None;
            foreach (var program in programs)
            {
                access |= program.Reads(name);
                if ((access & Access.Unsafe) != 0) return results[name] = TextureSampling.Unknown;
            }
            masks[name] = (TextureChannels)((int)(access & Access.AllChannels) / (int)Access.Red);
            return results[name] = (access & Access.Explicit) != 0 ? TextureSampling.ExplicitMip :
                (access & Access.Implicit) != 0 ? TextureSampling.Filtered : TextureSampling.Unknown;
        }
    }
}
