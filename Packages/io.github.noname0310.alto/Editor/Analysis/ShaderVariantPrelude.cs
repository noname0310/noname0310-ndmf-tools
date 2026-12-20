using System;
using System.Collections.Generic;
using System.Text;

namespace Noname.AvatarTools.Analysis
{
    // Unity can emit an unused "static const int KEY = 0;" for the off
    // alternative of a keyword, and omit it for the on alternative. Only
    // canonicalize the auxiliary D3D layout input, after the full linked
    // source comparison. Unity always sees the unmodified program.
    internal static class ShaderVariantPrelude
    {
        private const string Origin = "#line 1 \"\"";
        private const string Declaration = "static const int ";
        private const string Zero = " = 0;";

        internal static string LayoutInput(string native, string verified, HashSet<string> alternatives)
        {
            if (alternatives == null || alternatives.Count == 0 || string.IsNullOrEmpty(verified) ||
                native == null || !native.StartsWith(Origin + "\n", StringComparison.Ordinal)) return verified;
            // Require two native location markers surrounding an uninterrupted
            // run of injected declarations. Never match an authored global
            // in a function, cbuffer, include, or the shader body.
            int start = Origin.Length + 1, end = native.IndexOf("\n#line ", start, StringComparison.Ordinal);
            if (end < start || end - start > 65536 || verified.Length <= end - Origin.Length ||
                verified[0] != '\n' || string.CompareOrdinal(native, start, verified, 1, end + 1 - start) != 0)
                return verified;

            StringBuilder output = null;
            int copied = 0;
            for (int at = start; at < end;)
            {
                int stop = native.IndexOf('\n', at);
                int nameStart = at + Declaration.Length;
                int length = stop - Zero.Length - nameStart;
                if (length <= 0 || string.CompareOrdinal(native, at, Declaration, 0, Declaration.Length) != 0 ||
                    string.CompareOrdinal(native, stop - Zero.Length, Zero, 0, Zero.Length) != 0)
                    return verified;
                for (int i = 0; i < length; i++)
                    if (i == 0 ? !PpLexer.IdentifierStart(native[nameStart]) : !PpLexer.IdentifierPart(native[nameStart + i]))
                        return verified;
                string name = native.Substring(nameStart, length);
                // A substring match anywhere else (including an alias, a
                // redeclaration or a longer identifier) keeps the declaration.
                if (alternatives.Contains(name) && verified.IndexOf(name, StringComparison.Ordinal) == nameStart - Origin.Length &&
                    verified.IndexOf(name, nameStart - Origin.Length + length, StringComparison.Ordinal) < 0)
                {
                    if (output == null)
                    {
                        if (!ClosedProgram(native, verified)) return verified;
                        output = new StringBuilder(verified.Length);
                    }
                    output.Append(verified, copied, at - Origin.Length - copied);
                    copied = stop + 1 - Origin.Length;
                }
                at = stop + 1;
            }
            return output == null ? verified : output.Append(verified, copied, verified.Length - copied).ToString();
        }

        // The verified text has had #line removed. Do not reason across
        // remaining macro expansion, token pasting, or source-position reads.
        private static bool ClosedProgram(string native, string program)
        {
            // Normalize joins escaped lines before stripping comments. A
            // keyword can be assembled across the splice, so check the raw input.
            if (native.Contains("\\\n") || native.Contains("\\\r") ||
                program.Contains("__LINE__") || program.Contains("__FILE__")) return false;
            const string warning = "#pragma warning ";
            for (int i = program.IndexOf('#'); i >= 0; i = program.IndexOf('#', i + 1))
                if (string.CompareOrdinal(program, i, warning, 0, warning.Length) != 0) return false;
            return true;
        }
    }
}
