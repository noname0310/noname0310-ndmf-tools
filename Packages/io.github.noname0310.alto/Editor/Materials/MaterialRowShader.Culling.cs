using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using static Noname.AvatarTools.Materials.MaterialRowBindings;
using Program = Noname.AvatarTools.Materials.MaterialProgramSource.Program;

namespace Noname.AvatarTools.Materials
{
    internal static partial class MaterialRowShader
    {
        private const string FaceSemantic = "SV_IsFrontFace";
        private const string FaceInput = Prefix + "FaceInput";
        private const string FaceParameter = ", bool " + FaceInput + " : " + FaceSemantic;
        private const string Front = Prefix + "Front";

        private static bool IsFacing(string name) =>
            string.Equals(name, FaceSemantic, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "VFACE", StringComparison.OrdinalIgnoreCase);

        // VFACE is signed. SV_IsFrontFace is a Boolean. Use an existing
        // semantic when present, including conditional argument macros.
        // https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-semantics
        private static string FaceExpression(PpToken[] words, int index)
        {
            if (index < 3 || words[index - 1].Text != ":" || words[index - 2].Kind != PpTokenKind.Identifier)
                throw new InvalidOperationException("ambiguous front-face semantic");
            var type = words[index - 3].Text;
            var name = words[index - 2].Text;
            if (string.Equals(words[index].Text, FaceSemantic, StringComparison.OrdinalIgnoreCase) && type == "bool")
                return name;
            if (string.Equals(words[index].Text, "VFACE", StringComparison.OrdinalIgnoreCase) && type == "float")
                return name + " > 0";
            throw new InvalidOperationException("unsupported front-face type");
        }

        private static string FrontFacing(Program program, int start, int end, Edits edits, HashSet<string> inserted,
            out string parameter)
        {
            parameter = "";
            for (int i = start; i < end; i++)
            {
                string symbol = program.At(i);
                if (IsFacing(symbol)) return FaceExpression(program.Tokens, i);
                if (!program.Definitions.Contains(symbol)) continue;
                var macros = program.Macros.Where(m => m.Name == symbol).ToArray();
                if (!macros.Any(m => m.Tokens.Any(t => IsFacing(t.Text)))) continue;
                bool function = macros[0].Parameters != null;
                int last = function && program.At(i + 1) == "(" ? program.Match(i + 1) : i;
                if (last < i || last >= end || function && last == i) throw new InvalidOperationException("unsupported face input macro");
                var arg = Prefix + "FaceArg_" + symbol;
                var read = Prefix + "FaceValue_" + symbol;
                if (inserted.Add(symbol))
                    foreach (var macro in macros)
                    {
                        if (function != (macro.Parameters != null) || macro.End <= 0)
                            throw new InvalidOperationException("ambiguous face input macro");
                        var fields = macro.Tokens;
                        if (fields.Length != 0 && (fields.Length != 5 || fields[0].Text != "," || !IsFacing(fields[4].Text)))
                            throw new InvalidOperationException("compound face input macro");
                        var signature = function ? "(" + string.Join(",", macro.Parameters) + ")" : "";
                        string expression = fields.Length == 0 ? FaceInput : FaceExpression(fields, 4);
                        // Place companion definitions in exactly the same
                        // preprocessor branch as their original declaration.
                        edits.Insert(macro.End, "\n#undef " + arg + "\n#undef " + read + "\n#define " + arg +
                            (fields.Length == 0 ? " " + FaceParameter : "") + "\n#define " + read + signature +
                            " " + expression + "\n");
                    }
                parameter = " " + arg;
                return read + (function ? program.Body.Substring(program.Tokens[i + 1].Offset,
                    program.Tokens[last].Offset + 1 - program.Tokens[i + 1].Offset) : "");
            }
            parameter = FaceParameter;
            return FaceInput;
        }
    }
}
