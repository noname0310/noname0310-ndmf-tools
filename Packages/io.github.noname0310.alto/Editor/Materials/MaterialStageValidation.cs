using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    // A stage can prove its own rewrites and compiled layouts, but not the
    // combined binding limit or that the whole program has a routed read.
    // Keep observations, not a per-stage "safe to merge" boolean.
    internal sealed class MaterialStageValidation
    {
        internal const string Kind = AnalysisCacheContracts.MaterialStageValidation;
        private readonly ContentFactCache cache;
        private readonly string key;
        private int reads;
        private readonly Dictionary<GraphicsTier, (int Peak, HashSet<string> Names)> seen = new();
        private readonly List<(GraphicsTier Tier, int Count, string[] Names)> changes = new();
        private int probeCount;

        internal bool Cached { get; private set; }
        internal bool HasRead => Volatile.Read(ref reads) != 0;
        internal void MarkRead() => Interlocked.Exchange(ref reads, 1);

        // The generated shader name carries a hash of the full program and
        // cannot be used as a pass identity. Retain all ShaderLab state,
        // declarations, shared blocks and line offsets. Each stage adds the
        // actual imported program on both sides, including its own directives.
        internal static string SharedLayout(string source) => SharedLayout(source, out _);

        internal static string SharedLayout(string source, out int[] programLines)
        {
            programLines = null;
            try
            {
                var layout = ShaderVertexIdRewriter.Layout.Parse(source, allowSharedPrograms: true, allowDependencies: true);
                var text = new System.Text.StringBuilder().Append(source, 0, layout.Name.Offset);
                int start = layout.Name.Offset + layout.Name.Length;
                var offsets = new List<int>();
                int omittedLines = 0;
                foreach (var block in layout.Programs)
                {
                    if (block.Prefix == "CGINCLUDE" || block.Prefix == "HLSLINCLUDE") continue;
                    text.Append(source, start, block.Offset - start).Append(block.Prefix);
                    int lines = 0;
                    for (int i = block.Offset; i < block.Offset + block.Length; i++)
                        if (source[i] == '\n' || source[i] == '\r' && (i + 1 >= source.Length || source[i + 1] != '\n')) lines++;
                    offsets.Add(omittedLines);
                    omittedLines += lines;
                    text.Append('\0').Append(block.Suffix);
                    start = block.Offset + block.Length;
                }
                text.Append(source, start, source.Length - start);
                programLines = offsets.ToArray();
                return ContentFactCache.TextDigest(text.ToString());
            }
            catch (Exception e) when (e is InvalidOperationException || e is ArgumentException || e is PpException)
            { return null; }
        }

        internal static string Key(ContentFactCache cache, string identity, string contract, int subshader, int pass,
            ShaderType stage, BuildTarget target, string before, string after, string layout, string vertex,
            string fragment, string[][] alternatives, GraphicsTier[] tiers)
        {
            if (identity == null || layout == null || string.IsNullOrEmpty(before) || string.IsNullOrEmpty(after)) return null;
            var parts = new string[12 + alternatives.Length];
            parts[0] = identity; parts[1] = contract; parts[2] = subshader.ToString(); parts[3] = pass.ToString();
            parts[4] = stage.ToString(); parts[5] = target.ToString();
            parts[6] = ContentFactCache.TextDigest(before); parts[7] = ContentFactCache.TextDigest(after);
            parts[8] = layout; parts[9] = vertex; parts[10] = fragment;
            parts[11] = string.Join(",", tiers);
            for (int i = 0; i < alternatives.Length; i++) parts[12 + i] = string.Join("\0", alternatives[i]);
            return cache.Key(Kind, parts);
        }

        internal MaterialStageValidation(ContentFactCache cache, string key)
        { this.cache = cache; this.key = key; }

        internal static MaterialStageValidation Open(ContentFactCache cache, string key, GraphicsTier[] levels)
        {
            if (key == null) return null;
            return cache.TryRead(Kind, key, reader => Read(cache, key, levels, reader), out var loaded)
                ? loaded : new MaterialStageValidation(cache, key);
        }

        private static MaterialStageValidation Read(ContentFactCache cache, string key, GraphicsTier[] levels, BinaryReader reader)
        {
            var result = new MaterialStageValidation(cache, key) { Cached = true };
            if (reader.ReadBoolean()) result.MarkRead();
            result.probeCount = ContentFactCache.Count(reader, 1);
            int length = ContentFactCache.Count(reader, 65536);
            if (result.probeCount > length) throw new InvalidDataException("missing probe layout");
            for (int i = 0; i < length; i++)
            {
                var tier = (GraphicsTier)reader.ReadInt32();
                if (Array.IndexOf(levels, tier) < 0) throw new InvalidDataException("unknown layout tier");
                int count = ContentFactCache.Count(reader, 64);
                var names = new string[ContentFactCache.Count(reader, count)];
                for (int j = 0; j < names.Length; j++) names[j] = reader.ReadString();
                result.changes.Add((tier, count, names));
            }
            return result;
        }

        // Replay in sweep order, including the first-variant probes. The
        // fallback planner uses exactly the bindings known at an overflow.
        internal void Replay(MaterialTextureBudget budget, int subshader, int pass, ShaderType stage, bool probe,
            MaterialRowShader.LinkedProof proof)
        {
            if (!Cached) throw new InvalidOperationException("incomplete stage validation");
            for (int i = probe ? 0 : probeCount; i < (probe ? probeCount : changes.Count); i++)
            {
                var item = changes[i];
                budget.ObserveBindings(subshader, pass, item.Tier, stage, item.Count, item.Names, true);
            }
            if (!probe && HasRead) proof?.MarkRead();
        }

        internal void Record(GraphicsTier tier, int count, string[] bindings, bool probe)
        {
            if (count == 0) return;
            if (!seen.TryGetValue(tier, out var state)) state = (0, new HashSet<string>(StringComparer.Ordinal));
            List<string> names = null;
            foreach (var name in bindings)
                if (state.Names.Add(name)) (names ??= new List<string>()).Add(name);
            if (count <= state.Peak && names == null) return;
            changes.Add((tier, count, names?.ToArray() ?? Array.Empty<string>()));
            seen[tier] = (Math.Max(state.Peak, count), state.Names);
            if (probe) probeCount = changes.Count;
        }

        // Called only after all workers have completed and Unity accepted
        // every required layout. A failed or interrupted sweep is a miss.
        internal void Commit()
        {
            if (Cached || key == null || changes.Count > 65536) return;
            cache.Store(Kind, key, writer =>
            {
                writer.Write(HasRead); writer.Write(probeCount); writer.Write(changes.Count);
                foreach (var item in changes)
                {
                    writer.Write((int)item.Tier); writer.Write(item.Count); writer.Write(item.Names.Length);
                    foreach (var name in item.Names) writer.Write(name ?? "");
                }
            });
        }
    }
}
