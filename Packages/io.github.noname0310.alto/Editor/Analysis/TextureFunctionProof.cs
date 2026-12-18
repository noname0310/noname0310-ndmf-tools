using System;
using System.Collections.Generic;
using System.Linq;

namespace Noname.AvatarTools.Analysis
{
    // Duplicating a function that samples a material texture is legal only
    // when it has value semantics. Check the expanded program, including all
    // overloads of every transitive callee that could match. Do not treat an
    // arbitrary function accepting a texture as equivalent to Sample().
    internal sealed class TextureFunctionProof
    {
        private readonly ShaderInputProgram program;
        private readonly HashSet<ShaderInputProgram.Function> active = new();
        private readonly HashSet<ShaderInputProgram.Function> verified = new();

        internal TextureFunctionProof(string expanded)
        {
            program = new ShaderInputProgram(expanded, analyzeInitializers: false);
            if (program.Issue != null) throw new PpException(program.Issue);
        }

        private static bool Image(string type) => type is "Texture2D" or "TextureCube";

        internal string Verify(string name, int count, int texture = 0, string textureType = "Texture2D")
        {
            if (!program.Functions.TryGetValue(name, out var functions) || functions.Count != 1)
                throw new PpException("Unknown or overloaded texture function " + name);
            var f = functions[0];
            if (!f.SignatureComplete || count < 1 || f.Parameters.Length != count ||
                (uint)texture >= count || !Image(textureType) || f.Parameters[texture].Type != textureType ||
                f.Parameters.Count(p => Image(p.Type)) != 1 ||
                f.ReturnType != "float4" && f.ReturnType != "float3" &&
                f.ReturnType != "float2" && f.ReturnType != "float")
                throw new PpException("Unsupported texture signature " + name);
            Verify(f, texture);
            return f.ReturnType;
        }

        // UV expressions may themselves call helpers. The caller can select
        // any overload with the observed arity. A nested helper may write a
        // private local, but the argument expression must never write back
        // into the surrounding shader, even after the body was checked.
        internal void VerifyValue(string name, int count)
        {
            if (program.GlobalIdentifiers.Contains(name) || !program.Functions.TryGetValue(name, out var overloads))
                throw new PpException("Unresolved sample argument " + name);
            bool matched = false;
            foreach (var function in overloads)
            {
                if (!function.SignatureComplete)
                    throw new PpException("Ambiguous sample argument " + name);
                if (function.Parameters.Length != count) continue;
                if (!ShaderInputProgram.IsNumericType(function.ReturnType) ||
                    function.Parameters.Any(p => p.Output || p.ArrayLength != 0 || !ShaderInputProgram.IsNumericType(p.Type)))
                    throw new PpException("Unsupported sample argument signature " + name);
                Verify(function, -1);
                matched = true;
            }
            if (!matched) throw new PpException("No matching sample argument " + name);
        }

        private void Verify(ShaderInputProgram.Function function, int texture)
        {
            bool root = texture >= 0;
            if (!function.SignatureComplete ||
                !ShaderInputProgram.IsNumericType(function.ReturnType) && (root || function.ReturnType != "void") ||
                function.Parameters.Any(p => root && p.Output || p.ArrayLength != 0 ||
                    !ShaderInputProgram.IsNumericType(p.Type) && (!root || !Image(p.Type) && p.Type != "SamplerState")))
                throw new PpException("Unsupported parameter or output write in " + function.Name);
            if (verified.Contains(function)) return;
            // Overload sets form cycles in the conservative call graph.
            // Every member is checked once, including members still being
            // visited. The original and generated HLSL must both compile.
            if (active.Contains(function))
            {
                if (program.Functions[function.Name].Count == 1)
                    throw new PpException("Recursive texture function " + function.Name);
                return;
            }
            if (active.Count >= 32) throw new PpException("Deeply nested texture function");
            active.Add(function);
            try
            {
                InspectBody(function, texture);
                verified.Add(function);
            }
            catch
            {
                // A previously visited overload can depend on this method.
                // Discard the whole proof on failure, including such cycles.
                verified.Clear();
                throw;
            }
            finally { active.Remove(function); }
        }

        private void InspectBody(ShaderInputProgram.Function function, int texture)
        {
            bool root = texture >= 0;
            var locals = new HashSet<string>(function.Parameters.Select(p => p.Name), StringComparer.Ordinal);
            string At(int index) => program.At(index);
            void Local(int i)
            {
                string name = At(i);
                if (i < function.Begin || i >= function.End || !locals.Contains(name) || program.GlobalIdentifiers.Contains(name))
                    throw new PpException("Nonlocal or ambiguous write to " + name + " in " + function.Name);
            }
            for (int i = function.Begin; i < function.End; i++)
            {
                string token = At(i);
                switch (token)
                {
                    case "discard": case "asm": case "interface": case "static":
                    case "groupshared": case "volatile": case "++": case "--": case "::":
                    case "[": case "]":
                        throw new PpException("Unsupported operation in texture function " + function.Name);
                    case "=": case "*=": case "+=": case "-=": case "/=": case "%=":
                    case "^=": case "|=": case "&=": case "<<=": case ">>=":
                        Local(program.LValueRoot(i - 1));
                        continue;
                }
                if (program.Tokens[i].Kind != PpTokenKind.Identifier) continue;
                if (ShaderInputProgram.IsNumericType(token))
                {
                    // Includes simple comma declarations such as float s, c.
                    if (program.Tokens[i + 1].Kind == PpTokenKind.Identifier)
                    {
                        int cursor = i + 1;
                        locals.Add(At(cursor));
                        while (At(cursor + 1) == "," && program.Tokens[cursor + 2].Kind == PpTokenKind.Identifier)
                        {
                            cursor += 2;
                            locals.Add(At(cursor));
                        }
                    }
                    continue;
                }
                // No texture escape through another helper, resource query,
                // status result or global. The sampler itself may be separate.
                if (root && token == function.Parameters[texture].Name && At(i + 1) != ".")
                    throw new PpException("Texture escapes " + function.Name);
                if (At(i + 1) != "(" || token == "if" || token == "return") continue;
                int end = program.Partner[i + 1];
                if (At(i - 1) == ".")
                {
                    int reads = token switch
                    {
                        "Sample" => 2,
                        "SampleLevel" or "SampleBias" => 3,
                        "SampleGrad" => 4,
                        _ => 0
                    };
                    if (!root || reads == 0 || At(i - 2) != function.Parameters[texture].Name ||
                        program.Split(i + 2, end).Count() != reads)
                        throw new PpException("Unsupported resource method " + token);
                    continue;
                }
                if (program.Functions.TryGetValue(token, out var callees))
                {
                    // A shorter overload may forward to another arity of
                    // the same function. Inspect every matching signature.
                    var actual = program.Split(i + 2, end).ToArray();
                    bool found = false;
                    foreach (var callee in callees)
                    {
                        if (!callee.SignatureComplete || program.GlobalIdentifiers.Contains(token))
                            throw new PpException("Ambiguous function signature " + token);
                        if (callee.Parameters.Length != actual.Length) continue;
                        // Duplicating a call may only write to the private
                        // stack frame of the replicated computation. Verify
                        // every possible out/inout binding at this call site.
                        for (int a = 0; a < actual.Length; a++)
                        {
                            if (!callee.Parameters[a].Output) continue;
                            if (actual[a].End != actual[a].Begin + 1)
                                throw new PpException("Nonlocal or indirect output argument to " + token);
                            Local(actual[a].Begin);
                        }
                        found = true;
                        Verify(callee, -1);
                    }
                    if (!found) throw new PpException("Unresolved texture callee " + token);
                    continue;
                }
                if (token == "sincos")
                {
                    // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-sincos
                    var args = program.Split(i + 2, end).ToArray();
                    if (args.Length != 3 || args[1].End != args[1].Begin + 1 || args[2].End != args[2].Begin + 1)
                        throw new PpException("Ambiguous sincos output arguments");
                    Local(args[1].Begin);
                    Local(args[2].Begin);
                }
                else if (!ShaderInputFunctionProof.IsPureIntrinsic(token) && token != "fwidth" && token != "ddx" && token != "ddy")
                    throw new PpException("Unknown call in texture function " + token);
            }
        }
    }
}
