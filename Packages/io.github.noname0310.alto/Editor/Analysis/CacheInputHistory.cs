using System;
using System.IO;

namespace Noname.AvatarTools.Analysis
{
    // Diagnostic history is not evidence: it never authorizes a cache hit. Keep
    // only digests, not shader source, project settings or serialized credentials.
    internal static class CacheInputHistory
    {
        private const string Kind = "cache input history";

        internal static string CompareAndRecord(ContentFactCache cache, string identity, string[] labels, string[] inputs)
        {
            if (identity == null || labels.Length != inputs.Length) return "untracked input";
            string key = cache.Key(Kind, identity);
            var current = new string[inputs.Length];
            for (int i = 0; i < current.Length; i++) current[i] = ContentFactCache.TextDigest(inputs[i]);
            bool found = cache.TryRead(Kind, key, Read, out string[] previous);
            string reason = !found || previous.Length != current.Length ? "first observation" : null;
            if (reason == null)
                for (int i = 0; i < current.Length; i++)
                    if (current[i] != previous[i]) reason = reason == null ? labels[i] : reason + ", " + labels[i];
            if (reason != null) cache.Store(Kind, key, writer =>
            {
                writer.Write(current.Length);
                foreach (string digest in current) writer.Write(digest);
            });
            return reason ?? "artifact unavailable";
        }

        private static string[] Read(BinaryReader reader)
        {
            int count = ContentFactCache.Count(reader, 64);
            var values = new string[count];
            for (int i = 0; i < count; i++) values[i] = reader.ReadString();
            return values;
        }
    }
}
