using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Noname.AvatarTools.Analysis
{
    // Pass-wide syntax only. The target, stage, include proof, material flags
    // and lighting scope are separate inputs to the consumers of these facts.
    internal sealed class ShaderVariantDirectives
    {
        internal readonly List<(bool Conditional, string[] Words)> Pragmas = new();
        internal bool HasIncludes { get; private set; }
        internal bool HasPragmaIncludes { get; private set; }
        internal bool Complete { get; private set; }

        internal static ShaderVariantDirectives Read(string source)
        {
            source ??= "";
            const string kind = AnalysisCacheContracts.PassVariantDirectives;
            var cache = ContentFactCache.Shared;
            string key = ContentFactCache.Enabled && source.Length >= 16384
                ? cache.Key(kind, ContentFactCache.TextDigest(source)) : null;
            if (key != null && cache.TryRead(kind, key, Load, out ShaderVariantDirectives known)) return known;

            var result = new ShaderVariantDirectives();
            try
            {
                result.Visit(new PpDocument("<pass directives>", source, directivesOnly: true).Body, false);
                result.Complete = true;
            }
            catch (PpException)
            {
                // Never use a partial pragma inventory, including skip_variants.
                return new ShaderVariantDirectives();
            }
            if (key != null) cache.Store(kind, key, result.Save);
            return result;
        }

        private void Visit(List<PpInstruction> instructions, bool conditional)
        {
            foreach (var step in instructions)
                switch (step.Directive)
                {
                    case "conditional":
                        foreach (var branch in step.Branches) Visit(branch.Body, true);
                        break;
                    case "include": HasIncludes = true; break;
                    case "include_with_pragmas": HasPragmaIncludes = true; break;
                    case "pragma":
                        if (step.Tokens.Length != 0)
                            Pragmas.Add((conditional, step.Tokens.Select(token => token.Text).ToArray()));
                        break;
                }
        }

        private void Save(BinaryWriter writer)
        {
            writer.Write(HasIncludes);
            writer.Write(HasPragmaIncludes);
            writer.Write(Pragmas.Count);
            foreach (var (conditional, words) in Pragmas)
            {
                writer.Write(conditional);
                writer.Write(words.Length);
                foreach (string word in words) writer.Write(word);
            }
        }

        private static ShaderVariantDirectives Load(BinaryReader reader)
        {
            var result = new ShaderVariantDirectives
            {
                HasIncludes = reader.ReadBoolean(), HasPragmaIncludes = reader.ReadBoolean(), Complete = true
            };
            int count = reader.ReadInt32();
            if ((uint)count > 65536) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                bool conditional = reader.ReadBoolean();
                int length = reader.ReadInt32();
                if (length < 1 || length > 65536) throw new InvalidDataException();
                var words = new string[length];
                for (int w = 0; w < length; w++) words[w] = reader.ReadString();
                result.Pragmas.Add((conditional, words));
            }
            return result;
        }
    }
}
