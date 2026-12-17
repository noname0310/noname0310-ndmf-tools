using System;
using System.Collections.Generic;
using System.IO;

namespace Noname.AvatarTools.Analysis
{
    // UsePass imports a named pass from a supported subshader. Keep every possible
    // match, including names repeated in other subshaders, plus inherited inputs.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-UsePass.html
    internal sealed class ShaderPassInputs
    {
        private readonly Dictionary<string, HashSet<string>> named = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> shared = new(StringComparer.Ordinal);

        internal HashSet<string> For(string pass)
        {
            if (string.IsNullOrEmpty(pass)) return shared;
            if (!named.TryGetValue(pass, out var names))
                named.Add(pass, names = new HashSet<string>(StringComparer.Ordinal));
            return names;
        }

        internal void Include(HashSet<string> destination, ISet<string> selected, IEnumerable<string> all)
        {
            if (selected == null || selected.Count == 0)
            { destination.UnionWith(all); return; }

            foreach (string name in selected)
            {
                // Imports through another UsePass and generated surface passes
                // may not have a matching lexical pass. Never infer absence here.
                if (string.IsNullOrEmpty(name) || !named.TryGetValue(name, out var matches))
                { destination.UnionWith(all); return; }
                destination.UnionWith(matches);
            }
            destination.UnionWith(shared);
        }

        internal void Write(BinaryWriter writer)
        {
            WriteSet(shared);
            writer.Write(named.Count);
            foreach (var pair in named) { writer.Write(pair.Key); WriteSet(pair.Value); }

            void WriteSet(HashSet<string> inputs)
            {
                writer.Write(inputs.Count);
                foreach (string value in inputs) writer.Write(value);
            }
        }

        internal void Read(BinaryReader reader)
        {
            ReadSet(shared);
            int count = ContentFactCache.Count(reader);
            for (int i = 0; i < count; i++) ReadSet(For(reader.ReadString()));

            void ReadSet(HashSet<string> inputs)
            {
                int length = ContentFactCache.Count(reader);
                for (int j = 0; j < length; j++) inputs.Add(reader.ReadString());
            }
        }
    }
}
